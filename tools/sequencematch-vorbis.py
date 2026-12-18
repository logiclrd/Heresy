import argparse
import json
import os
import subprocess
import sys


def extract_packet_hashes(filepath: str) -> list[str]:
  """Runs ffprobe to extract the SHA-256 hash of every audio packet in stream a:0."""
  cmd = [
      "ffprobe",
      "-v",
      "error",
      "-select_streams",
      "a:0",
      "-show_packets",
      "-show_data_hash",
      "sha256",
      "-show_entries",
      "packet=data_hash",
      "-of",
      "json",
      filepath,
  ]

  try:
    result = subprocess.run(cmd, capture_output=True, text=True, check=True)
  except FileNotFoundError:
    print(
        "Error: 'ffprobe' not found. Please ensure FFmpeg is installed and in"
        " your PATH.",
        file=sys.stderr,
    )
    sys.exit(1)
  except subprocess.CalledProcessError as e:
    print(f"Error running ffprobe on {filepath}:\n{e.stderr}", file=sys.stderr)
    sys.exit(1)

  # FFprobe can also output packet side data, e.g. a Metadata Update
  # marker on the first packet. Only compare the actual packet data hash.
  return [packet["data_hash"] for packet in json.loads(result.stdout).get("packets", [])]


def build_suffix_array(seq: list[int]) -> list[int]:
  """Builds a suffix array in O(N log N) time using prefix doubling."""
  n = len(seq)
  sa = list(range(n))
  rank = list(seq)
  tmp = [0] * n
  k = 1

  while k < n:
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


def build_lcp_kasai(seq: list[int], sa: list[int]) -> list[int]:
  """Builds the Longest Common Prefix (LCP) array in O(N) time."""
  n = len(seq)
  rank = [0] * n
  for i, suffix_idx in enumerate(sa):
    rank[suffix_idx] = i

  lcp = [0] * n
  h = 0
  for i in range(n):
    if rank[i] > 0:
      j = sa[rank[i] - 1]
      while i + h < n and j + h < n and seq[i + h] == seq[j + h]:
        h += 1
      lcp[rank[i]] = h
      if h > 0:
        h -= 1
  return lcp


def find_lcs_packets(
    hashes1: list[str], hashes2: list[str]
) -> tuple[int, int, int]:
  """Finds the longest contiguous sequence of matching packet hashes.

  Returns: (start_idx_in_file1, start_idx_in_file2, length)
  """
  if not hashes1 or not hashes2:
    return 0, 0, 0

  # Intern unique hash strings into compact integer IDs (0, 1, 2, ...)
  # This makes sorting and comparisons drastically faster and uses minimal RAM.
  hash_to_id: dict[str, int] = {}
  seq1 = [hash_to_id.setdefault(h, len(hash_to_id)) for h in hashes1]
  seq2 = [hash_to_id.setdefault(h, len(hash_to_id)) for h in hashes2]

  len1 = len(seq1)
  combined = seq1 + seq2
  n = len(combined)

  sa = build_suffix_array(combined)
  lcp = build_lcp_kasai(combined, sa)

  max_len = 0
  best_i1 = 0
  best_i2 = 0

  for i in range(1, n):
    idx1, idx2 = sa[i - 1], sa[i]
    in_first_1 = idx1 < len1
    in_first_2 = idx2 < len1

    if in_first_1 != in_first_2:
      if in_first_1:
        f1_start, f2_start = idx1, idx2 - len1
      else:
        f1_start, f2_start = idx2, idx1 - len1

      # Prevent match from bleeding across the boundary between file 1 and file 2
      max_possible = min(len1 - f1_start, len(seq2) - f2_start)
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
    width: int = 70,
) -> str:
  """Renders a scaled ASCII alignment graph with '|' aligned across both files."""
  max_before = max(before1, before2)
  max_after = max(after1, after2)
  total_span = max_before + shared + max_after

  if total_span == 0:
    return "File 1: (no packets)\nFile 2: (no packets)"

  def scale(val: int) -> int:
    if val == 0:
      return 0
    return max(1, round((val / total_span) * width))

  shared_chars = scale(shared) if shared > 0 else 0
  b1_chars = scale(before1)
  b2_chars = scale(before2)
  a1_chars = scale(after1)
  a2_chars = scale(after2)

  max_b_chars = max(b1_chars, b2_chars)
  pad1 = " " * (max_b_chars - b1_chars)
  pad2 = " " * (max_b_chars - b2_chars)

  line1 = f"File 1: {pad1}{'.' * b1_chars}{'|' * shared_chars}{'.' * a1_chars}"
  line2 = f"File 2: {pad2}{'.' * b2_chars}{'|' * shared_chars}{'.' * a2_chars}"

  return f"{line1}\n{line2}"


def main():
  parser = argparse.ArgumentParser(
      description=(
          "Find the longest common contiguous sequence of audio packets between"
          " two Ogg Vorbis files."
      )
  )
  parser.add_argument("file1", help="Path to the first Ogg Vorbis file")
  parser.add_argument("file2", help="Path to the second Ogg Vorbis file")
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

  print("Extracting packet hashes via ffprobe...", file=sys.stderr)
  hashes1 = extract_packet_hashes(args.file1)
  hashes2 = extract_packet_hashes(args.file2)

  idx1, idx2, shared_len = find_lcs_packets(hashes1, hashes2)

  before1 = idx1
  after1 = len(hashes1) - (idx1 + shared_len)

  before2 = idx2
  after2 = len(hashes2) - (idx2 + shared_len)

  print("\n=== Longest Common Packet Sequence Summary ===")
  print(f"File 1 ({os.path.basename(args.file1)}): {len(hashes1):,} packets")
  print(
      f"  Before: {before1:,} packets | Shared: {shared_len:,} packets | After:"
      f" {after1:,} packets"
  )
  print(f"File 2 ({os.path.basename(args.file2)}): {len(hashes2):,} packets")
  print(
      f"  Before: {before2:,} packets | Shared: {shared_len:,} packets | After:"
      f" {after2:,} packets"
  )
  print("\n=== Alignment Graph ('.' = differing, '|' = shared) ===")
  print(
      render_alignment_graph(
          before1, shared_len, after1, before2, after2, width=args.width
      )
  )


if __name__ == "__main__":
  main()


