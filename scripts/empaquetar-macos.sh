#!/usr/bin/env bash
#
# Monta BeatTag.app para macOS y lo deja empaquetado en la raíz del repositorio.
#
# Se ejecuta EN un Mac (los runners macos-latest de GitHub Actions). Lo usan tanto la CI de cada
# commit como la publicación de una versión, para que lo que se prueba y lo que se entrega sean
# exactamente lo mismo.
#
# Produce DOS paquetes, uno por procesador. No uno universal: .NET compila las DLL de su runtime para
# un procesador concreto (con .NET 10.0.12, 92 de las 213 del paquete), y lipo solo une los
# ejecutables y las bibliotecas nativas. El universal que se publicaba llevaba las de arm64 también
# para Intel, y el runtime se niega a cargar las de otro procesador.
#
#   scripts/empaquetar-macos.sh          los dos
#   scripts/empaquetar-macos.sh arm64    solo el de Apple Silicon
#   scripts/empaquetar-macos.sh intel    solo el de Intel
#
# Salida (.tar.gz porque conserva los permisos; el zip no):
#   BeatTag-macos-arm64.tar.gz
#   BeatTag-macos-intel.tar.gz

set -euo pipefail

case "${1:-}" in
    arm64) RID=osx-arm64; ARQUITECTURA=arm64 ;;
    intel) RID=osx-x64;   ARQUITECTURA=x86_64 ;;
    "")    "$0" arm64; "$0" intel; exit ;;
    *)     echo "Uso: $0 [arm64|intel]" >&2; exit 2 ;;
esac

RAIZ="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SLN="$RAIZ/EtiquetadorNet"
PROYECTO="$SLN/Etiquetador.App/Etiquetador.App.csproj"
APP="$RAIZ/BeatTag.app"
MACOS="$APP/Contents/MacOS"
PAQUETE="$RAIZ/BeatTag-macos-$1.tar.gz"

echo "==> Compilando para $RID"
rm -rf "$APP"
mkdir -p "$MACOS" "$APP/Contents/Resources"
dotnet publish "$PROYECTO" -c Release -r "$RID" --self-contained -o "$MACOS" --nologo -v q
chmod +x "$MACOS/BeatTag"

VERSION=$(grep -oE 'Version = "[0-9]+\.[0-9]+\.[0-9]+"' "$SLN/Etiquetador.Core/AppInfo.cs" \
          | grep -oE '[0-9]+\.[0-9]+\.[0-9]+' || echo "0.0.0")
echo "==> Versión $VERSION"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>               <string>BeatTag</string>
  <key>CFBundleDisplayName</key>        <string>BeatTag</string>
  <key>CFBundleIdentifier</key>         <string>com.joseramos.beattag</string>
  <key>CFBundleExecutable</key>         <string>BeatTag</string>
  <key>CFBundlePackageType</key>        <string>APPL</string>
  <key>CFBundleVersion</key>            <string>$VERSION</string>
  <key>CFBundleShortVersionString</key> <string>$VERSION</string>
  <key>CFBundleIconFile</key>           <string>beattag</string>
  <key>LSMinimumSystemVersion</key>     <string>12.0</string>
  <key>NSHighResolutionCapable</key>    <true/>
</dict>
</plist>
PLIST

# El icono se convierte del .ico de Windows. Si falla, la aplicación se queda con el icono genérico:
# por un icono no se tumba una compilación.
echo "==> Icono"
if sips -s format png "$SLN/Etiquetador.App/Assets/beattag.ico" --out /tmp/beattag.png >/dev/null 2>&1; then
    rm -rf /tmp/beattag.iconset && mkdir -p /tmp/beattag.iconset
    for t in 16 32 128 256 512; do
        sips -z "$t" "$t" /tmp/beattag.png --out "/tmp/beattag.iconset/icon_${t}x${t}.png" >/dev/null 2>&1 || true
        sips -z "$((t * 2))" "$((t * 2))" /tmp/beattag.png --out "/tmp/beattag.iconset/icon_${t}x${t}@2x.png" >/dev/null 2>&1 || true
    done
    if iconutil -c icns /tmp/beattag.iconset -o "$APP/Contents/Resources/beattag.icns" 2>/dev/null; then
        echo "    icono incrustado"
    else
        echo "    sin icono (iconutil no pudo)"
    fi
else
    echo "    sin icono (sips no pudo leer el .ico)"
fi

# Firma local, sin cuenta de Apple. El ejecutable sale de .NET ya firmado, pero solo él: con el resto
# del .app sin sellar, macOS puede decir que «está dañada» y no ofrecer «Abrir igualmente». Con esta
# firma sigue avisando, pero deja autorizarla.
echo "==> Firma local"
codesign --force --deep --sign - "$APP"

echo "==> Comprobaciones"
test -x "$MACOS/BeatTag"
plutil -lint "$APP/Contents/Info.plist"
test "$(lipo -archs "$MACOS/BeatTag")" = "$ARQUITECTURA"
du -sh "$APP"

# Se comprime en .tar.gz y no en .zip: el zip pierde el permiso de ejecución y, sin él, el paquete
# descargado no arranca de ninguna manera.
echo "==> Comprimiendo"
rm -f "$PAQUETE"
tar -czf "$PAQUETE" -C "$RAIZ" BeatTag.app
ls -lh "$PAQUETE"

rm -rf "$APP"

# Para que se pueda comprobar desde fuera sin permisos de administrador sobre los registros.
if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
    echo "- **$(basename "$PAQUETE")** $VERSION · \`$ARQUITECTURA\`" >> "$GITHUB_STEP_SUMMARY"
fi
echo "::notice title=$(basename "$PAQUETE")::version $VERSION · $ARQUITECTURA"
