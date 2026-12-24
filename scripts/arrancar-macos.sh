#!/usr/bin/env bash
#
# Arranca un paquete de macOS recién descomprimido y comprueba que sigue en marcha a los 20 segundos.
# Compilar y pasar las pruebas no dice si el paquete arranca: el universal que se publicó hasta la
# 1.11.0 llevaba para Intel las DLL del runtime de arm64, y nada lo detectó.
#
#   scripts/arrancar-macos.sh BeatTag-macos-arm64.tar.gz
#
# Hay que ejecutarlo en un equipo con el procesador del paquete, no con Rosetta. Lo usan la CI y la
# publicación de una versión.

set -euo pipefail

PAQUETE="$1"
TEMPORAL="$(mktemp -d)"
EJECUTABLE="$TEMPORAL/BeatTag.app/Contents/MacOS/BeatTag"
trap 'rm -rf "$TEMPORAL"' EXIT

tar -xzf "$PAQUETE" -C "$TEMPORAL"
# La firma de lo que no es un ejecutable (las DLL) va en atributos extendidos, que se pueden perder al
# comprimir. Aquí arrancaría igual, sin cuarentena; a quien la descarga, macOS puede dársela por dañada.
codesign --verify --deep --strict "$TEMPORAL/BeatTag.app" || {
    echo "::error title=Firma rota::La firma local de $(basename "$PAQUETE") no es válida una vez descomprimido"
    exit 1
}
if [ "$(lipo -archs "$EJECUTABLE")" != "$(uname -m)" ]; then
    echo "::error title=Procesador distinto::$PAQUETE es para $(lipo -archs "$EJECUTABLE") y este equipo es $(uname -m)"
    exit 1
fi

# Carpeta personal vacía, para no tocar la de verdad. macOS mira CFFIXED_USER_HOME antes que HOME.
export HOME="$TEMPORAL/casa" CFFIXED_USER_HOME="$TEMPORAL/casa"
mkdir -p "$HOME/Documents"

"$EJECUTABLE" > "$TEMPORAL/salida.log" 2>&1 &
pid=$!
for _ in $(seq 20); do
    sleep 1
    kill -0 "$pid" 2>/dev/null || break
done

# Un fallo al montar el motor o al pintar la ventana no cierra la aplicación: deja un informe. Por eso
# no basta con que el proceso siga vivo. La carpeta personal empieza vacía: cualquier informe es de ahora.
motivo=""
if ! kill -0 "$pid" 2>/dev/null; then
    codigo=0; wait "$pid" || codigo=$?
    motivo="se ha cerrado al arrancar (código $codigo)"
elif [ -n "$(find "$HOME" -name 'crash_*.log')" ]; then
    motivo="sigue en marcha, pero ha dejado un informe de error"
fi
kill -9 "$pid" 2>/dev/null || true
wait "$pid" 2>/dev/null || true

echo "==> Lo que ha escrito la aplicación"
cat "$TEMPORAL/salida.log"
find "$HOME" -name '*.log' -exec cat {} +

if [ -n "$motivo" ]; then
    echo "::error title=No arranca::$(basename "$PAQUETE") $motivo"
    exit 1
fi
echo "::notice title=Arranca::$(basename "$PAQUETE") sigue en marcha a los 20 segundos ($(uname -m))"
