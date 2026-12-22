#!/bin/sh
# Writes the small fragmented MP4 and WebM files the segment parser tests use (testdata/segments). Made with ffmpeg 8.0.1; the
# content is generated test patterns and tones.
set -eu
out="$(dirname "$0")/../testdata/segments"
mkdir -p "$out"
ff() { ffmpeg -hide_banner -loglevel error -y "$@"; }
video() { echo "-f lavfi -i testsrc2=size=$1:rate=25:duration=2"; }
audio="-f lavfi -i sine=frequency=440:sample_rate=48000:duration=2"
exact="-map_metadata -1 -fflags +bitexact -flags:v +bitexact -flags:a +bitexact"
frag="-movflags +frag_keyframe+empty_moov+default_base_moof"
h264="-c:v libx264 -pix_fmt yuv420p -g 12 -keyint_min 12 -sc_threshold 0 -bf 2 -b:v 60k"

ff $(video 320x180) $h264 $exact $frag "$out/video-180.mp4"
ff $(video 640x360) $h264 $exact $frag "$out/video-360.mp4"
ff $audio -c:a aac -b:a 32k $exact $frag -frag_duration 500000 "$out/audio-aac.mp4"
ff $(video 320x180) $audio $h264 -c:a aac -b:a 32k $exact $frag "$out/muxed.mp4"

vp9="-c:v libvpx-vp9 -g 12 -keyint_min 12 -b:v 60k -deadline realtime -cpu-used 8"
vp8="-c:v libvpx -g 12 -keyint_min 12 -b:v 60k -deadline realtime -cpu-used 8"
# ffmpeg states every Cluster size; the tests rewrite them to "unknown" for that variant.
ff $(video 320x180) $vp9 $exact -cluster_time_limit 500 "$out/video-vp9.webm"
ff $(video 640x360) $vp9 $exact -cluster_time_limit 500 "$out/video-vp9-360.webm"
ff $audio -c:a libopus -b:a 32k $exact -cluster_time_limit 500 "$out/audio-opus.webm"
ff $audio -ac 2 -c:a libvorbis -b:a 48k $exact -cluster_time_limit 500 "$out/audio-vorbis.webm"
ff $(video 320x180) $audio $vp8 -c:a libvorbis -b:a 32k $exact -cluster_time_limit 500 "$out/muxed-known.webm"
ff $(video 320x180) $audio $vp9 -c:a libopus -b:a 32k $exact -cluster_time_limit 500 "$out/muxed-vp9.webm"
