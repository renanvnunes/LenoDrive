#!/usr/bin/env bash
# Gera o pacote .deb do LenoDrive (amd64) em dist/.
# Uso: packaging/build-deb.sh
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$ROOT/LenoDrive.csproj"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$PROJECT")"
ARCH="amd64"
PKG="lenodrive_${VERSION}_${ARCH}"
BUILD="$ROOT/dist/build/$PKG"
OUT="$ROOT/dist/$PKG.deb"

echo "==> LenoDrive $VERSION"
rm -rf "$BUILD"
mkdir -p "$BUILD/DEBIAN" "$BUILD/usr/lib/lenodrive" "$BUILD/usr/bin" \
         "$BUILD/usr/share/applications" "$BUILD/usr/share/icons/hicolor" "$BUILD/usr/share/doc/lenodrive"

echo "==> Compilando (Native AOT)"
dotnet publish "$PROJECT" -c Release -r linux-x64 -o "$ROOT/dist/publish" --nologo -v quiet

# Binário e bibliotecas nativas (sem os símbolos de depuração .dbg)
install -m 755 "$ROOT/dist/publish/lenodrive" "$BUILD/usr/lib/lenodrive/lenodrive"
install -m 644 "$ROOT/dist/publish/"*.so "$BUILD/usr/lib/lenodrive/"
ln -s ../lib/lenodrive/lenodrive "$BUILD/usr/bin/lenodrive"

echo "==> Gerando ícones"
"$ROOT/dist/publish/lenodrive" --export-icons "$BUILD/usr/share/icons/hicolor"

# Selos de sincronização no Nautilus
install -D -m 644 "$ROOT/packaging/nautilus/lenodrive.py" "$BUILD/usr/share/nautilus-python/extensions/lenodrive.py"
for icon in synced syncing waiting ignored; do
  install -D -m 644 "$ROOT/packaging/nautilus/lenodrive-$icon.svg" \
    "$BUILD/usr/share/icons/hicolor/scalable/emblems/lenodrive-$icon.svg"
done

cat > "$BUILD/usr/share/applications/lenodrive.desktop" <<DESKTOP
[Desktop Entry]
Type=Application
Name=LenoDrive
GenericName=Sincronização com o OneDrive
Comment=Cliente não oficial do OneDrive
Exec=/usr/bin/lenodrive
Icon=lenodrive
Terminal=false
Categories=Network;FileTransfer;Utility;
Keywords=onedrive;microsoft;nuvem;cloud;sync;sincronizar;
StartupWMClass=lenodrive
DESKTOP

# Licença no formato de copyright do Debian
{
  echo "Format: https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/"
  echo "Upstream-Name: LenoDrive"
  echo
  echo "Files: *"
  echo "Copyright: 2026 Renan Nunes"
  echo "License: MIT"
  sed -n '3,$p' "$ROOT/LICENSE" | sed 's/^$/./; s/^/ /'
} > "$BUILD/usr/share/doc/lenodrive/copyright"

SIZE_KB="$(du -sk "$BUILD/usr" | cut -f1)"
cat > "$BUILD/DEBIAN/control" <<CONTROL
Package: lenodrive
Version: $VERSION
Architecture: $ARCH
Maintainer: Renan Nunes <renan@lenodrive.invalid>
Installed-Size: $SIZE_KB
Depends: libc6, libx11-6, libxrandr2, libxi6, libxcursor1, libice6, libsm6, libfontconfig1, zlib1g, xdg-utils, libsecret-tools, pkexec
Recommends: python3-nautilus, libnotify-bin
Section: net
Priority: optional
Homepage: https://github.com
Description: Cliente não oficial do OneDrive para Linux
 Sincroniza pastas do OneDrive (contas Microsoft pessoais) com uma pasta
 do computador, nos dois sentidos, com escolha das pastas, tratamento de
 conflitos, exclusões pela lixeira e ícone na bandeja.
 .
 Projeto não oficial, sem afiliação com a Microsoft.
CONTROL

# Permissões padrão do Debian (independente do umask): 755 diretórios/executáveis, 644 arquivos
chmod -R u=rwX,go=rX "$BUILD"
chmod 755 "$BUILD/usr/lib/lenodrive/lenodrive"

echo "==> Empacotando"
dpkg-deb --root-owner-group --build "$BUILD" "$OUT" >/dev/null
echo "==> Pronto: $OUT ($(du -h "$OUT" | cut -f1))"
