import argparse
import os
import sys

# Optional C-speed boost: if `pydivsufsort` is installed, use it (handles 10MB+ in <1s).
# Otherwise, fall back to pure Python prefix-doubling suffix array.
try:
  from pydivsufsort import divsufsort

  HAS_DIVSUFSORT = True
except ImportError:
  HAS_DIVSUFSORT = False


def build_suffix_array_pure_python(data: bytes) -> list[int]:
  """Builds a suffix array in O(N log N) time using prefix doubling."""
  n = len(data)
  sa = list(range(n))
  rank = list(data)
  tmp = [0] * n
  k = 1

  while k < n:
    # Sort based on (rank[i], rank[i + k])
    sa.sort(key=lambda i: (rank[i], rank[i + k] if i + k < n else -1))

    tmp[sa[0]] = 0
    for i in range(1, n):
      prev, curr = sa[i - 1], sa[i]
      prev_key = (rank[prev], rank[prev + k] if prev + k < n else -1)
      curr_key = (rank[curr], rank[curr + k] if curr + k < n else -1)
      tmp[curr] = tmp[prev] + (1 if curr_key > prev_key else 0)

    rank[:] = tmp
    if rank[sa[-1]] == n - 1:
      break
    k <<= 1

  return sa


def build_lcp_kasai(data: bytes, sa: list[int]) -> list[int]:
  """Builds the Longest Common Prefix (LCP) array in O(N) time."""
  n = len(data)
  rank = [0] * n
  for i, suffix_idx in enumerate(sa):
    rank[suffix_idx] = i

  lcp = [0] * n
  h = 0
  for i in range(n):
    if rank[i] > 0:
      j = sa[rank[i] - 1]
      while i + h < n and j + h < n and data[i + h] == data[j + h]:
        h += 1
      lcp[rank[i]] = h
      if h > 0:
        h -= 1
  return lcp


def find_lcs_binary(data1: bytes, data2: bytes) -> tuple[int, int, int]:
  """Finds the longest common substring between two byte sequences.

  Returns: (start_idx_in_file1, start_idx_in_file2, length)
  """
  if not data1 or not data2:
    return 0, 0, 0

  len1 = len(data1)
  # Combine both files into one byte buffer.
  # We track boundaries via index rather than a sentinel byte since binary files can contain 0x00-0xFF.
  combined = data1 + data2
  n = len(combined)

  if HAS_DIVSUFSORT:
    sa = divsufsort(combined).tolist()
  else:
    sa = build_suffix_array_pure_python(combined)

  lcp = build_lcp_kasai(combined, sa)

  max_len = 0
  best_i1 = 0
  best_i2 = 0

  for i in range(1, n):
    idx1, idx2 = sa[i - 1], sa[i]
    # Check if adjacent suffixes in the sorted array belong to different files
    in_first_1 = idx1 < len1
    in_first_2 = idx2 < len1

    if in_first_1 != in_first_2:
      # Clamp LCP so a match in file 1 cannot bleed across the boundary into file 2
      if in_first_1:
        f1_start, f2_start = idx1, idx2 - len1
      else:
        f1_start, f2_start = idx2, idx1 - len1

      max_possible = min(len1 - f1_start, len(data2) - f2_start)
      effective_lcp = min(lcp[i], max_possible)

      if effective_lcp > max_len:
        max_len = effective_lcp
        best_i1 = f1_start
        best_i2 = f2_start

  return best_i1, best_i2, max_len


def render_alignment_graph(
    before1: int,
    shared: int,
    after1: int,
    before2: int,
    after2: int,
    width: int = 80,
) -> str:
  """Renders a scaled ASCII alignment graph with '|' aligned across both files."""
  # Total span needed to align the shared section vertically
  max_before = max(before1, before2)
  max_after = max(after1, after2)
  total_span = max_before + shared + max_after

  if total_span == 0:
    return "File 1: (empty)\nFile 2: (empty)"

  # Calculate character counts proportional to the total alignment span
  def scale(val: int) -> int:
    if val == 0:
      return 0
    return max(1, round((val / total_span) * width))

  shared_chars = scale(shared) if shared > 0 else 0
  b1_chars = scale(before1)
  b2_chars = scale(before2)
  a1_chars = scale(after1)
  a2_chars = scale(after2)

  # Pad the shorter "before" prefix with spaces so the '|' blocks start at the exact same column
  max_b_chars = max(b1_chars, b2_chars)
  pad1 = " " * (max_b_chars - b1_chars)
  pad2 = " " * (max_b_chars - b2_chars)

  line1 = f"File 1: {pad1}{'.' * b1_chars}{'|' * shared_chars}{'.' * a1_chars}"
  line2 = f"File 2: {pad2}{'.' * b2_chars}{'|' * shared_chars}{'.' * a2_chars}"

  return f"{line1}\n{line2}"


def main():
  parser = argparse.ArgumentParser(
      description="Find the longest common substring between two binary files."
  )
  parser.add_argument("file1", help="Path to the first binary file")
  parser.add_argument("file2", help="Path to the second binary file")
  parser.add_argument(
      "-w",
      "--width",
      type=int,
      default=70,
      help="Max character width for the text graph (default: 70)",
  )
  args = parser.parse_args()

  for path in (args.file1, args.file2):
    if not os.path.isfile(path):
      print(f"Error: File not found -> {path}", file=sys.stderr)
      sys.exit(1)

  with open(args.file1, "rb") as f1, open(args.file2, "rb") as f2:
    data1 = f1.read()
    data2 = f2.read()

  if not HAS_DIVSUFSORT and (len(data1) + len(data2)) > 2_000_000:
    print(
        "Note: Running pure-Python suffix array on >2MB data. "
        "Install 'pydivsufsort' (pip install pydivsufsort) for ~50x faster"
        " C-speed execution.\n",
        file=sys.stderr,
    )

  idx1, idx2, shared_len = find_lcs_binary(data1, data2)

  before1 = idx1
  after1 = len(data1) - (idx1 + shared_len)

  before2 = idx2
  after2 = len(data2) - (idx2 + shared_len)

  # Summary Output
  print("=== Longest Common Substring Summary ===")
  print(f"File 1 ({os.path.basename(args.file1)}): {len(data1):,} bytes total")
  print(
      f"  Before: {before1:,} bytes | Shared: {shared_len:,} bytes | After:"
      f" {after1:,} bytes"
  )
  print(f"File 2 ({os.path.basename(args.file2)}): {len(data2):,} bytes total")
  print(
      f"  Before: {before2:,} bytes | Shared: {shared_len:,} bytes | After:"
      f" {after2:,} bytes"
  )
  print("\n=== Alignment Graph ('.' = differing, '|' = shared) ===")
  print(
      render_alignment_graph(
          before1, shared_len, after1, before2, after2, width=args.width
      )
  )


if __name__ == "__main__":
  main()

