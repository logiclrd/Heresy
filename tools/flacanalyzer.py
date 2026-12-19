import argparse
from concurrent.futures import ThreadPoolExecutor, as_completed
import json
import os
import shutil
import statistics
import subprocess
import sys
import tempfile
import uuid
from pathlib import Path


def check_dependencies():
    """Verify that ffmpeg, ffprobe, and Xiph's flac CLI are in PATH."""
    missing = [tool for tool in ("ffmpeg", "ffprobe", "flac") if not shutil.which(tool)]
    if missing:
        print(
            f"Error: Missing required tool(s) in PATH: {', '.join(missing)}.",
            file=sys.stderr,
        )
        sys.exit(1)


def get_audio_info(filepath: Path) -> dict | None:
    """Extract duration, sample rate, and channel count using ffprobe."""
    cmd = [
        "ffprobe",
        "-v", "quiet",
        "-print_format", "json",
        "-show_format",
        "-show_streams",
        str(filepath),
    ]
    try:
        result = subprocess.run(cmd, capture_output=True, text=True, check=True)
        data = json.loads(result.stdout)

        audio_stream = next(
            (s for s in data.get("streams", []) if s.get("codec_type") == "audio"),
            None,
        )
        if not audio_stream:
            return None

        duration = float(data.get("format", {}).get("duration", 0.0))
        if duration <= 0.0:
            duration = float(audio_stream.get("duration", 0.0))

        sample_rate = int(audio_stream.get("sample_rate", 0))
        channels = int(audio_stream.get("channels", 0))

        if duration <= 0 or sample_rate <= 0 or channels <= 0:
            return None

        return {
            "duration": duration,
            "sample_rate": sample_rate,
            "channels": channels,
        }
    except (subprocess.CalledProcessError, json.JSONDecodeError, ValueError):
        return None


def measure_reencoded_flac_bitrate(
    filepath: Path,
    bit_depth: int,
    sample_rate: int,
    channels: int,
    duration: float,
    temp_dir: Path,
    compression_level: int = 5,
) -> float:
    """
    Stream raw PCM from ffmpeg directly into Xiph's `flac` CLI via stdin/stdout pipe,
    write a temporary FLAC scratch file, measure its effective bitrate in kbps, and
    delete the scratch file immediately.
    """
    # Raw PCM format parameters shared between ffmpeg output and flac --force-raw-format
    raw_specs = {
        8:  {"fmt": "u8",    "codec": "pcm_u8",    "sign": "unsigned"},
        16: {"fmt": "s16le", "codec": "pcm_s16le", "sign": "signed"},
        24: {"fmt": "s24le", "codec": "pcm_s24le", "sign": "signed"},
    }
    spec = raw_specs[bit_depth]

    # Unique filename per worker task to prevent collisions across threads
    temp_flac = temp_dir / f"scratch_{bit_depth}bit_{uuid.uuid4().hex}.flac"

    ffmpeg_cmd = [
        "ffmpeg",
        "-v", "quiet",
        "-i", str(filepath),
        "-f", spec["fmt"],
        "-acodec", spec["codec"],
        "-ar", str(sample_rate),
        "-ac", str(channels),
        "pipe:1",
    ]

    flac_cmd = [
        "flac",
        "--silent",
        "--force",
        "--force-raw-format",
        "--endian=little",
        f"--sign={spec['sign']}",
        f"--channels={channels}",
        f"--bps={bit_depth}",
        f"--sample-rate={sample_rate}",
        f"-{compression_level}",
        "-",
        "-o", str(temp_flac),
    ]

    ffmpeg_proc = None
    flac_proc = None
    try:
        ffmpeg_proc = subprocess.Popen(
            ffmpeg_cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
        )
        flac_proc = subprocess.Popen(
            flac_cmd,
            stdin=ffmpeg_proc.stdout,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        # Allow ffmpeg to receive SIGPIPE if flac exits early
        if ffmpeg_proc.stdout:
            ffmpeg_proc.stdout.close()

        flac_rc = flac_proc.wait()
        ffmpeg_rc = ffmpeg_proc.wait()

        if ffmpeg_rc != 0 or flac_rc != 0:
            raise RuntimeError(
                f"Pipeline failed (ffmpeg={ffmpeg_rc}, flac={flac_rc}) for {filepath.name} @ {bit_depth}-bit"
            )

        file_size_bits = temp_flac.stat().st_size * 8
        return (file_size_bits / duration) / 1000.0
    finally:
        if ffmpeg_proc and ffmpeg_proc.poll() is None:
            ffmpeg_proc.kill()
        if flac_proc and flac_proc.poll() is None:
            flac_proc.kill()
        temp_flac.unlink(missing_ok=True)


def format_duration(seconds: float) -> str:
    """Format seconds into MM:SS.ms or HH:MM:SS."""
    mins, secs = divmod(seconds, 60)
    hours, mins = divmod(mins, 60)
    if hours >= 1:
        return f"{int(hours):02d}:{int(mins):02d}:{secs:05.2f}"
    return f"{int(mins):02d}:{secs:05.2f}"


def compute_stats(values: list[float]) -> dict[str, str]:
    """Calculate Min, Avg, Median, Max, and Mode for a list of bitrates."""
    if not values:
        return {"Min": "N/A", "Avg": "N/A", "Median": "N/A", "Max": "N/A", "Mode": "N/A"}

    rounded_vals = [round(v, 1) for v in values]
    modes = statistics.multimode(rounded_vals)
    mode_str = f"{modes[0]:.1f}" if len(modes) == 1 else f"{modes[0]:.1f} (+{len(modes)-1})"

    return {
        "Min": f"{min(values):.1f}",
        "Avg": f"{statistics.mean(values):.1f}",
        "Median": f"{statistics.median(values):.1f}",
        "Max": f"{max(values):.1f}",
        "Mode": mode_str,
    }


def print_grid(rows: list[dict]):
    """Render the results and summary statistics as a cleanly aligned ASCII table."""
    headers = [
        "Filename",
        "Length",
        "Sample Rate",
        "Channels",
        "8-bit FLAC (kbps)",
        "16-bit FLAC (kbps)",
        "24-bit FLAC (kbps)",
    ]

    table_data = []
    for r in rows:
        table_data.append([
            r["filename"],
            format_duration(r["duration"]),
            f"{r['sample_rate']} Hz",
            str(r["channels"]),
            f"{r['br_8']:.1f}",
            f"{r['br_16']:.1f}",
            f"{r['br_24']:.1f}",
        ])

    stats_8 = compute_stats([r["br_8"] for r in rows])
    stats_16 = compute_stats([r["br_16"] for r in rows])
    stats_24 = compute_stats([r["br_24"] for r in rows])

    summary_metrics = ["Min", "Avg", "Median", "Max", "Mode"]
    summary_rows = []
    for metric in summary_metrics:
        summary_rows.append([
            f"SUMMARY: {metric}",
            "-",
            "-",
            "-",
            stats_8[metric],
            stats_16[metric],
            stats_24[metric],
        ])

    all_rows = [headers] + table_data + summary_rows
    col_widths = [
        max(len(str(row[i])) for row in all_rows)
        for i in range(len(headers))
    ]

    def format_row(row_items: list[str]) -> str:
        formatted = []
        for idx, item in enumerate(row_items):
            if idx == 0:
                formatted.append(item.ljust(col_widths[idx]))
            else:
                formatted.append(item.rjust(col_widths[idx]))
        return " | ".join(formatted)

    separator = "-+-".join("-" * w for w in col_widths)
    double_separator = "=+=".join("=" * w for w in col_widths)

    print()
    print(format_row(headers))
    print(double_separator)
    for row in table_data:
        print(format_row(row))
    print(separator)
    for s_row in summary_rows:
        print(format_row(s_row))
    print()


def main():
    default_workers = os.cpu_count() or 4

    parser = argparse.ArgumentParser(
        description="Re-encode audio files in parallel to 8/16/24-bit scratch FLACs via piped Xiph flac."
    )
    parser.add_argument(
        "directory",
        nargs="?",
        default=".",
        help="Target directory to scan (defaults to current directory).",
    )
    parser.add_argument(
        "-r", "--recursive",
        action="store_true",
        help="Search subdirectories recursively.",
    )
    parser.add_argument(
        "-c", "--compression-level",
        type=int,
        choices=range(0, 9),
        default=5,
        metavar="0-8",
        help="Xiph FLAC compression level from 0 (fastest) to 8 (smallest), default is 5.",
    )
    parser.add_argument(
        "-j", "--workers",
        type=int,
        default=default_workers,
        help=f"Number of concurrent encoding jobs (defaults to CPU count: {default_workers}).",
    )
    args = parser.parse_args()

    check_dependencies()

    target_dir = Path(args.directory).resolve()
    if not target_dir.is_dir():
        print(f"Error: '{target_dir}' is not a valid directory.", file=sys.stderr)
        sys.exit(1)

    extensions = {".wav", ".mp3", ".flac"}
    iterator = target_dir.rglob("*") if args.recursive else target_dir.iterdir()
    audio_files = sorted(
        p for p in iterator
        if p.is_file() and p.suffix.lower() in extensions
    )

    if not audio_files:
        print(f"No .wav, .mp3, or .flac files found in '{target_dir}'.")
        sys.exit(0)

    print(f"Scanning metadata for {len(audio_files)} file(s)...")

    # Gather metadata in parallel first
    file_records: dict[int, dict] = {}
    with ThreadPoolExecutor(max_workers=args.workers) as pool:
        info_futures = {
            pool.submit(get_audio_info, fp): (idx, fp)
            for idx, fp in enumerate(audio_files)
        }
        for future in as_completed(info_futures):
            idx, fp = info_futures[future]
            rel_name = str(fp.relative_to(target_dir))
            info = future.result()
            if not info:
                print(f"Skipping (unreadable metadata): {rel_name}", file=sys.stderr)
                continue
            file_records[idx] = {
                "path": fp,
                "filename": rel_name,
                "duration": info["duration"],
                "sample_rate": info["sample_rate"],
                "channels": info["channels"],
                "bitrates": {},
            }

    if not file_records:
        print("No valid audio files could be processed.")
        sys.exit(0)

    total_jobs = len(file_records) * 3
    print(
        f"Encoding {len(file_records)} file(s) ({total_jobs} FLAC passes) "
        f"using {args.workers} worker(s) at compression level -{args.compression_level}..."
    )

    failed_indices = set()
    completed_jobs = 0

    with tempfile.TemporaryDirectory(prefix="flac_bitrate_") as tmp:
        temp_path = Path(tmp)
        with ThreadPoolExecutor(max_workers=args.workers) as pool:
            encode_futures = {}
            for idx, rec in file_records.items():
                for depth in (8, 16, 24):
                    fut = pool.submit(
                        measure_reencoded_flac_bitrate,
                        rec["path"],
                        depth,
                        rec["sample_rate"],
                        rec["channels"],
                        rec["duration"],
                        temp_path,
                        args.compression_level,
                    )
                    encode_futures[fut] = (idx, depth)

            for future in as_completed(encode_futures):
                idx, depth = encode_futures[future]
                completed_jobs += 1
                try:
                    br = future.result()
                    file_records[idx]["bitrates"][depth] = br
                except Exception as exc:
                    if idx not in failed_indices:
                        print(f"\nError encoding {file_records[idx]['filename']}: {exc}", file=sys.stderr)
                        failed_indices.add(idx)

                # Live single-line progress indicator
                print(f"\rProgress: {completed_jobs}/{total_jobs} passes completed", end="", flush=True)

    print()  # Newline after progress indicator

    # Assemble results in original sorted file order
    results = []
    for idx in sorted(file_records.keys()):
        if idx in failed_indices:
            continue
        rec = file_records[idx]
        if len(rec["bitrates"]) == 3:
            results.append({
                "filename": rec["filename"],
                "duration": rec["duration"],
                "sample_rate": rec["sample_rate"],
                "channels": rec["channels"],
                "br_8": rec["bitrates"][8],
                "br_16": rec["bitrates"][16],
                "br_24": rec["bitrates"][24],
            })

    if results:
        print_grid(results)
    else:
        print("No valid audio files could be processed.")


if __name__ == "__main__":
    main()
