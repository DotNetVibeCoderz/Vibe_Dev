#!/bin/sh
# Builds dotcode-<rid>.pkg (macOS installer) from a folder holding dotcode, README.md and LICENSE.
#   sh install/packaging/build-pkg.sh pkg osx-arm64 0.9.0 dist
# Installs /usr/local/bin/dotcode (already on PATH). The package only installs on the matching CPU.
set -eu
BIN_DIR=$1; RID=$2; VERSION=$3; OUT_DIR=${4:-dist}
case "$RID" in
  osx-arm64) HOST_ARCH=arm64 ;;
  osx-x64) HOST_ARCH=x86_64 ;;
  *) echo "unsupported rid: $RID" >&2; exit 2 ;;
esac
PKG_VERSION=${VERSION%%-*}
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

mkdir -p "$WORK/root/usr/local/bin" "$WORK/root/usr/local/share/doc/dotcode" "$OUT_DIR"
install -m 755 "$BIN_DIR/dotcode" "$WORK/root/usr/local/bin/dotcode"
install -m 644 "$BIN_DIR/README.md" "$BIN_DIR/LICENSE" "$WORK/root/usr/local/share/doc/dotcode/"

pkgbuild --root "$WORK/root" --identifier com.gravicode.dotcode --version "$PKG_VERSION" \
  --install-location / --ownership recommended "$WORK/dotcode-component.pkg"

productbuild --synthesize --package "$WORK/dotcode-component.pkg" "$WORK/distribution.xml"
# Title, and restrict to the CPU the binary was built for.
perl -0pi -e 's/hostArchitectures="[^"]*"//; s/<options /<options hostArchitectures="'"$HOST_ARCH"'" /; s#(<installer-gui-script[^>]*>)#$1\n    <title>DotCode '"$PKG_VERSION"'<\/title>#' "$WORK/distribution.xml"
productbuild --distribution "$WORK/distribution.xml" --package-path "$WORK" "$OUT_DIR/dotcode-$RID.pkg"
echo "Built $OUT_DIR/dotcode-$RID.pkg (version $PKG_VERSION, $HOST_ARCH)"
