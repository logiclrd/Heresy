#!/usr/bin/env python3
import os
import struct
import sys

# MPEG Version IDs (2 bits)
MPEG_VERSIONS = {
    0: "2.5",
    1: None,   # Reserved
    2: "2",
    3: "1",
}

# MPEG Layer IDs (2 bits)
MPEG_LAYERS = {
    0: None,   # Reserved
    1: "III",
    2: "II",
    3: "I",
}

# Bitrates in kbps: (MPEG_Version, Layer) -> list of 16 values
BITRATES = {
    ("1", "I"):    [None, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448, None],
    ("1", "II"):   [None, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, None],
    ("1", "III"):  [None, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, None],
    ("2", "I"):    [None, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256, None],
    ("2", "II"):   [None, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, None],
    ("2", "III"):  [None, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, None],
}
BITRATES[("2.5", "I")] = BITRATES[("2", "I")]
BITRATES[("2.5", "II")] = BITRATES[("2", "II")]
BITRATES[("2.5", "III")] = BITRATES[("2", "III")]

# Sample rates in Hz: MPEG_Version -> list of 4 values
SAMPLE_RATES = {
    "1":   [44100, 48000, 32000, None],
    "2":   [22050, 24000, 16000, None],
    "2.5": [11025, 12000, 8000, None],
}

# Logical PCM frames (samples per channel) per MPEG packet
SAMPLES_PER_FRAME = {
    ("1", "I"):    384,
    ("1", "II"):   1152,
    ("1", "III"):  1152,
    ("2", "I"):    384,
    ("2", "II"):   1152,
    ("2", "III"):  576,
    ("2.5", "I"):  384,
    ("2.5", "II"): 1152,
    ("2.5", "III"): 576,
}

CHANNEL_MODES = {
    0: "Stereo",
    1: "Joint Stereo",
    2: "Dual Channel",
    3: "Mono",
}

def skip_id3v2(data: bytes) -> int:
    """Returns the byte offset right after an ID3v2 tag, if present at offset 0."""
    if len(data) >= 10 and data[:3] == b"ID3":
        size = (
            ((data[6] & 0x7F) << 21)
            | ((data[7] & 0x7F) << 14)
            | ((data[8] & 0x7F) << 7)
            | (data[9] & 0x7F)
        )
        footer_size = 10 if (data[5] & 0x10) else 0
        return 10 + size + footer_size
    return 0

def parse_frame_header(header_bytes: bytes):
    """Decodes a 4-byte MPEG audio header. Returns dict or None if invalid."""
    if len(header_bytes) < 4:
        return None

    header = struct.unpack(">I", header_bytes)[0]
    if (header & 0xFFE00000) != 0xFFE00000:
        return None

    version = MPEG_VERSIONS.get((header >> 19) & 0x03)
    layer = MPEG_LAYERS.get((header >> 17) & 0x03)
    protection_bit = (header >> 16) & 0x01
    bitrate_idx = (header >> 12) & 0x0F
    samplerate_idx = (header >> 10) & 0x03
    padding_bit = (header >> 9) & 0x01
    channel_mode_id = (header >> 6) & 0x03

    if not version or not layer:
        return None

    bitrate_kbps = BITRATES[(version, layer)][bitrate_idx]
    sample_rate = SAMPLE_RATES[version][samplerate_idx]
    if not bitrate_kbps or not sample_rate:
        return None

    pcm_frames = SAMPLES_PER_FRAME[(version, layer)]
    bitrate_bps = bitrate_kbps * 1000

    if layer == "I":
        packet_size = ((12 * bitrate_bps // sample_rate) + padding_bit) * 4
    else:
        slot_divisor = 144 if version == "1" else 72
        packet_size = (slot_divisor * bitrate_bps // sample_rate) + padding_bit

    return {
        "version": version,
        "layer": layer,
        "crc": protection_bit == 0,
        "bitrate_kbps": bitrate_kbps,
        "sample_rate": sample_rate,
        "padding": padding_bit,
        "channels": CHANNEL_MODES[channel_mode_id],
        "packet_size": packet_size,
        "pcm_frames": pcm_frames,
    }

def parse_vbr_and_lame_info(packet_bytes: bytes):
    """
    Detects Xing/Info/VBRI VBR metadata frames and extracts LAME/Lavf encoder_delay & encoder_padding.
    Returns (is_metadata_frame, encoder_delay, encoder_padding, encoder_str).
    """
    if b"VBRI" in packet_bytes[:64]:
        return True, 0, 0, None

    for marker in (b"Xing", b"Info"):
        idx = packet_bytes.find(marker)
        if idx != -1 and idx < 64:
            flags = struct.unpack(">I", packet_bytes[idx + 4 : idx + 8])[0]
            lame_offset = idx + 8
            if flags & 0x01:
                lame_offset += 4    # Frames field
            if flags & 0x02:
                lame_offset += 4    # Bytes field
            if flags & 0x04:
                lame_offset += 100  # TOC field
            if flags & 0x08:
                lame_offset += 4    # Quality field

            # FFmpeg writes "LavfXX.XX" instead of "LAME3.100" in the 9-byte version slot
            if len(packet_bytes) >= lame_offset + 36:
                raw_ver = packet_bytes[lame_offset : lame_offset + 9]
                if raw_ver[:4] in (b"LAME", b"Lavf", b"Lavc"):
                    enc_ver = raw_ver.split(b"\x00")[0].decode("ascii", errors="replace").strip()
                    delay_pad = struct.unpack(">I", b"\x00" + packet_bytes[lame_offset + 21 : lame_offset + 24])[0]
                    encoder_delay = (delay_pad >> 12) & 0xFFF
                    encoder_padding = delay_pad & 0xFFF
                    return True, encoder_delay, encoder_padding, enc_ver

            return True, 0, 0, None

    return False, 0, 0, None

def process_mp3(filepath: str):
    if not os.path.isfile(filepath):
        print(f"Error: File not found: {filepath}", file=sys.stderr)
        sys.exit(1)

    with open(filepath, "rb") as f:
        data = f.read()

    # Check for trailing ID3v1 tag (128 bytes at end starting with 'TAG')
    end_offset = len(data)
    if end_offset >= 128 and data[-128:-125] == b"TAG":
        end_offset -= 128

    offset = skip_id3v2(data)
    packet_index = 0
    audio_packet_count = 0
    cumulative_pcm_frame = 0
    encoder_delay = 0
    encoder_padding = 0
    header_printed = False

    print(
        f"{'Packet #':<10} | {'Byte Offset':<12} | {'Bitrate':<10} | "
        f"{'Size':<8} | {'Raw PCM Offset':<16} | {'Adjusted PCM Offset'}"
    )
    print("-" * 88)

    while offset + 4 <= end_offset:
        info = parse_frame_header(data[offset : offset + 4])

        if info is None:
            offset += 1
            continue

        if offset + info["packet_size"] > end_offset:
            break

        packet_bytes = data[offset : offset + info["packet_size"]]

        if not header_printed:
            print(
                f"# Stream Info: MPEG-{info['version']} Layer {info['layer']}, "
                f"{info['sample_rate']} Hz, {info['channels']}",
                file=sys.stderr,
            )
            header_printed = True

        # Inspect Packet 0 for Xing/Info/VBRI and LAME encoder delay metadata
        if packet_index == 0:
            is_meta, encoder_delay, encoder_padding, lame_ver = parse_vbr_and_lame_info(packet_bytes)
            if is_meta:
                meta_note = f"{lame_ver}, delay={encoder_delay}, padding={encoder_padding}" if lame_ver else "No LAME tag"
                print(f"# Metadata Frame: {meta_note}", file=sys.stderr)
                print(
                    f"{packet_index:<10} | {offset:<12} | {str(info['bitrate_kbps']) + ' kbps':<10} | "
                    f"{str(info['packet_size']) + ' B':<8} | {'N/A (Metadata)':<16} | N/A (Metadata)"
                )
                offset += info["packet_size"]
                packet_index += 1
                continue

        adjusted_pcm_offset = cumulative_pcm_frame - encoder_delay

        print(
            f"{packet_index:<10} | {offset:<12} | {str(info['bitrate_kbps']) + ' kbps':<10} | "
            f"{str(info['packet_size']) + ' B':<8} | {cumulative_pcm_frame:<16} | {adjusted_pcm_offset}"
        )

        cumulative_pcm_frame += info["pcm_frames"]
        offset += info["packet_size"]
        packet_index += 1
        audio_packet_count += 1

    print("-" * 88)
    expected_real_pcm = max(0, cumulative_pcm_frame - encoder_delay - encoder_padding)
    print(
        f"# Audio Packets: {audio_packet_count} | Raw PCM Frames: {cumulative_pcm_frame} | "
        f"Adjusted Audio Frames: {expected_real_pcm} (delay={encoder_delay}, padding={encoder_padding})",
        file=sys.stderr,
    )

if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(f"Usage: python {sys.argv[0]} <path_to_mp3>", file=sys.stderr)
        sys.exit(1)

    process_mp3(sys.argv[1])

