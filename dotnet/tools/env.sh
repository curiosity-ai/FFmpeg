# Sourced by the scripts. FFREF: reference ffmpeg built by build-reference.sh. FFNET: the port (Release build).
_dn="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
: "${FFREF_DIR:=$_dn/artifacts/reference}"
: "${FFREF:=$FFREF_DIR/ffmpeg}"
: "${FATE:=$_dn/artifacts/fate-suite}"
FFNET_DLL="$_dn/src/FFmpeg.Tool/bin/Release/net11.0/ffmpeg-net.dll"
ffnet() { dotnet "$FFNET_DLL" "$@"; }
export FFREF FFREF_DIR FATE
