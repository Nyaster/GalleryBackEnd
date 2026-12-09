#!/bin/sh
# Recreate the synthetic fixtures using FFmpeg with libx264, libvpx and libopus.
set -eu
cd "$(dirname "$0")"
clip() {
    ffmpeg -y -hide_banner -loglevel error -f lavfi -i testsrc2=size=64x48:rate=5 "$@"
}
clip -t 0.4 -c:v libx264 -pix_fmt yuv420p h264-silent.mp4
ffmpeg -y -hide_banner -loglevel error -f lavfi -i color=white:size=64x48:rate=5:duration=4 \
    -vf "drawbox=color=black:t=fill:enable='lt(t,1)'" -c:v libx264 -pix_fmt yuv420p black-opening.mp4
clip -f lavfi -i sine=frequency=440 -t 0.4 -c:v libx264 -pix_fmt yuv420p -c:a aac h264-aac.mp4
ffmpeg -y -hide_banner -loglevel error -i h264-aac.mp4 -c copy -brand cmfc compatible-brand.mp4
ffmpeg -y -hide_banner -loglevel error -display_rotation 90 -i h264-silent.mp4 -c copy rotated.mp4
clip -f lavfi -i sine=frequency=440 -t 0.4 -c:v libvpx -c:a libopus vp8-opus.webm
clip -t 0.4 -c:v libvpx vp8-silent.webm
clip -t 0.4 -c:v libvpx-vp9 vp9-silent.webm
clip -f lavfi -i sine=frequency=440 -t 0.4 -c:v libvpx-vp9 -c:a libopus vp9-opus.webm
ffmpeg -y -hide_banner -loglevel error -i vp8-opus.webm -c:v copy -c:a libvorbis unsupported-audio.webm
ffmpeg -y -hide_banner -loglevel error -f lavfi -i color=size=800x400 -vf setsar=2 -t 0.1 -c:v libx264 anamorphic.mp4
clip -t 0.4 -c:v mpeg4 unsupported.mp4
ffmpeg -y -hide_banner -loglevel error -i vp8-opus.webm -c copy generic-matroska.mkv
