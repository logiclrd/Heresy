# W3b MP3 Trim fixtures

Original deterministic synthesized tones, no external audio content. Generated from interleaved signed 16-bit little-endian PCM at 44100 Hz stereo, 22050 Hz mono, and 11025 Hz mono, 1.25 seconds. Left/mono: round(9000*sin(2*pi*(340*t+120*t*t))+4000*sin(2*pi*713*t)); right: round(8500*sin(2*pi*(517*t+83*t*t))+3000*sin(2*pi*997*t)). FFmpeg 7.1/libmp3lame: stereo VBR -q:a 5 -id3v2_version 3; MPEG-2 mono -b:a 48k -id3v2_version 0; MPEG-2.5 mono -b:a 32k -id3v2_version 0. The mono files' pre-existing FFmpeg Info gapless extensions were marked with the LAME dialect identifier and tag CRC refreshed, so NLayer recognizes their original 576-frame delay and true end padding. All encoded audio frames remain unmodified. ffprobe independently verified rates/channels and original packet offsets.

## W4e bit-reservoir wrap regression

`mpeg1-reservoir-wrap-vbr.mp3` is unmodified native libsndfile/LAME
output captured during the failed original
`ConvertedMp3CanBeTrimmedWithoutReencodingAndWithoutChangingExposedBits`
test: 100003 stereo float32 frames at 44100 Hz, seeded .NET Random(183217)
and the test's independent per-channel first-order filter, encoded at V2
using the shipped NAudio.SoundFile 3.1.0 / Linux x64 libsndfile 1.2.2.1
package. No external audio content. Size 52492 bytes, SHA-256
`8f635231bcde00d8db1db83e66879e6a3f01a5d2249a2058c481d1a5aeb93e08`.
Xing frame length 417, 88 audio frames, 576 encoder delay, 797 padding.
Independent packet traversal finds audio frame 28 (zero-based) ending at
byte 17845, cumulative main-data slots 16384; frame 29 borrows 441 bytes.
FFmpeg independently decoded 100003 stereo frames. NLayer 3.0.0 returned
87 raw frames worth of PCM while reporting 88; 3.0.1 fixes upstream
issue #59. Fixed bytes keep the regression independent of encoder output
variability on different platforms.
