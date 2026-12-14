#!/bin/sh
# Builds dotcode-<rid>.deb and dotcode-<rid>.rpm from a folder holding dotcode, README.md and LICENSE.
#   sh install/packaging/build-linux.sh pkg linux-x64 0.9.0 dist
# Needs dpkg-deb and rpmbuild (apt-get install rpm). Installs /usr/bin/dotcode.
set -eu
BIN_DIR=$1; RID=$2; VERSION=$3; OUT_DIR=${4:-dist}
case "$RID" in
  linux-x64) DEB_ARCH=amd64; RPM_ARCH=x86_64 ;;
  linux-arm64) DEB_ARCH=arm64; RPM_ARCH=aarch64 ;;
  *) echo "unsupported rid: $RID" >&2; exit 2 ;;
esac
# "0.9.0-ci.12" sorts before "0.9.0" in both formats when written with a tilde.
PKG_VERSION=$(echo "$VERSION" | sed 's/-/~/')
SUMMARY="Multi-LLM coding agent for the terminal"
DESCRIPTION="DotCode is a terminal coding agent that works with any LLM (Anthropic, OpenAI, Azure, Gemini, DeepSeek, Ollama and OpenAI-compatible servers). Built by Gravicode Studios, led by Kang Fadhil."
URL=https://github.com/DotNetVibeCoderz/Vibe_Dev
mkdir -p "$OUT_DIR"
OUT_DIR=$(cd "$OUT_DIR" && pwd)
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

# ---- .deb
ROOT="$WORK/deb"
mkdir -p "$ROOT/DEBIAN" "$ROOT/usr/bin" "$ROOT/usr/share/doc/dotcode"
install -m 755 "$BIN_DIR/dotcode" "$ROOT/usr/bin/dotcode"
install -m 644 "$BIN_DIR/README.md" "$ROOT/usr/share/doc/dotcode/README.md"
install -m 644 "$BIN_DIR/LICENSE" "$ROOT/usr/share/doc/dotcode/copyright"
cat > "$ROOT/DEBIAN/control" <<EOF
Package: dotcode
Version: $PKG_VERSION
Architecture: $DEB_ARCH
Maintainer: Gravicode Studios <$URL/issues>
Depends: libc6 (>= 2.35)
Recommends: git, ripgrep
Section: devel
Priority: optional
Homepage: $URL
Installed-Size: $(du -sk "$ROOT/usr" | cut -f1)
Description: $SUMMARY
 $DESCRIPTION
EOF
dpkg-deb --build --root-owner-group "$ROOT" "$OUT_DIR/dotcode-$RID.deb"

# ---- .rpm
mkdir -p "$WORK/rpm/SOURCES" "$WORK/rpm/SPECS"
cp "$BIN_DIR/dotcode" "$BIN_DIR/README.md" "$BIN_DIR/LICENSE" "$WORK/rpm/SOURCES/"
cat > "$WORK/rpm/SPECS/dotcode.spec" <<EOF
Name:           dotcode
Version:        $PKG_VERSION
Release:        1
Summary:        $SUMMARY
License:        MIT
URL:            $URL
BuildArch:      $RPM_ARCH
Source0:        dotcode
Source1:        README.md
Source2:        LICENSE
%global debug_package %{nil}
%global __strip /bin/true
%global _build_id_links none
AutoReqProv:    no
Requires:       glibc >= 2.35

%description
$DESCRIPTION

%install
install -D -m 755 %{SOURCE0} %{buildroot}/usr/bin/dotcode
install -D -m 644 %{SOURCE1} %{buildroot}/usr/share/doc/dotcode/README.md
install -D -m 644 %{SOURCE2} %{buildroot}/usr/share/licenses/dotcode/LICENSE

%files
/usr/bin/dotcode
%doc /usr/share/doc/dotcode/README.md
%license /usr/share/licenses/dotcode/LICENSE
EOF
rpmbuild -bb --define "_topdir $WORK/rpm" --target "$RPM_ARCH" "$WORK/rpm/SPECS/dotcode.spec"
cp "$WORK"/rpm/RPMS/*/dotcode-*.rpm "$OUT_DIR/dotcode-$RID.rpm"
echo "Built $OUT_DIR/dotcode-$RID.deb and .rpm (version $PKG_VERSION)"
