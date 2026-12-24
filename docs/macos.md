# BeatTag en macOS

Estado del port y qué queda. Todo lo que hay aquí está **medido**, no supuesto: sale de ejecutar
las cosas en un Mac real (los runners `macos-latest` de GitHub Actions, gratuitos porque este
repositorio es público).

## Qué funciona ya

En cada commit, un Mac de verdad compila los tres proyectos, pasa **todos los tests**, genera los dos
paquetes (Apple Silicon e Intel) y arranca cada uno en un equipo con su procesador. Ese trabajo es
bloqueante: si se rompe, el commit sale en rojo.

El núcleo entero cruza sin tocarlo — matching, scoring de proveedores, Mp3Gain, comparación de
huellas, EBU R128, listas M3U8, rekordbox, IA local — y la interfaz también, porque Avalonia es
multiplataforma. La publicación cruzada produce un Mach-O arm64 con sus `dylib` de Avalonia y Skia.

Efecto lateral del cambio de `net9.0-windows` a `net9.0`: **el ejecutable de Windows adelgazó de
60,4 a 47,2 MB**, porque arrastraba el runtime de escritorio (WinForms/WPF) que la aplicación nunca
usó.

**Las dos piezas de audio ya están portadas** (`Services/AudioSamples.cs`, `Services/AudioPreview.cs`):

- **Medir el volumen** (`AudioSamples.Abrir`): en Windows se usan los códecs del sistema, salvo con
  los AIFF y algunos WAV, que se leen con código gestionado. Fuera de Windows decodifica con **NLayer**, un MP3 en C# puro, sin binario que instalar
  ni empaquetar — se prefirió a ffmpeg porque la biblioteca del autor es MP3 casi en su totalidad
  (14.653 de 14.674 archivos) y así no hace falta distribuir ~80 MB de ffmpeg por plataforma.
  **Verificado contra 60 MP3 reales de la biblioteca del autor: medidas idénticas, bit a bit, a las
  de antes del cambio.** El pico sin recortar puede salirse de ±1 con NLayer en un MP3 muy alto (el
  códec de Windows recorta a 16 bits por el camino); se recorta a mano para que Windows y macOS midan
  lo mismo y no se desentonen con las 6.629 medidas ya guardadas. Otra cosa eran los picos falsos, de
  más de 10 dB, en VBR y en algunos CBR: un fallo de NLayer con los bloques cortos, que se corrige al
  crear el decodificador (`AudioSamples.DescompresorMp3`). Con la corrección, de 11,025 a 48 kHz la
  salida coincide muestra a muestra con la de ffmpeg, salvo dos restos: a 24 kHz algunas muestras
  difieren un poco (como mucho 0,044, sin mover el pico), y en algunos archivos NLayer se salta una
  trama (26 ms a 44,1 kHz). A 8 kHz, que es voz y no música, los picos falsos siguen, por otro fallo de
  NLayer. Los MP3 medidos antes en un Mac se vuelven a medir una vez.
  Los FLAC, M4A y AAC se convierten con **`afconvert`**, que también viene con macOS, a un WAV temporal
  que se borra nada más abrirlo. Los OGG, Opus y WMA no se leen allí, y se dice.
- **Escuchar el fragmento** (`AudioPreview`): en Windows usa MediaFoundationReader + WaveOutEvent. Fuera de Windows usa **`afplay`**, el reproductor de línea de
  comandos que trae macOS de serie — mismo patrón que ya usa la aplicación para fpcalc: proceso
  externo, nada que instalar. `afplay` no sabe empezar a mitad de archivo (solo cuánto reproducir,
  no desde dónde), así que el trozo desde el 25% se decodifica con `AudioSamples` y se escribe a un
  WAV temporal antes de lanzarlo.

`afconvert` sí se comprueba en la CI, con un FLAC y un M4A pequeños (`AudioConvertidoMacTests`).

Lo que NO se ha podido verificar, porque hace falta un Mac delante: que `afplay` de verdad reproduzca
el WAV y se oiga algo. El recorte en sí (que el WAV salga bien formado, con el trozo correcto) tiene
pruebas deterministas y pasa; lanzar el proceso y que salga sonido por el altavoz, no.

**Las otras cuatro piezas también están portadas:**

- **Credenciales** (`Etiquetador.Core/Secretos.cs`, `LlaveroMac.cs`). En Windows sigue siendo DPAPI,
  sin tocar: los `config.net.json` existentes se leen exactamente igual. En macOS se cifra con
  AES-GCM usando una clave de 32 bytes guardada en el **Llavero del usuario**. Se eligió el Llavero
  y no un archivo de clave con permisos restringidos porque solo el Llavero da la misma garantía que
  DPAPI: el secreto va ligado a la sesión, no a un archivo que se pueda copiar junto con la
  configuración. Se guarda una sola clave y con ella se cifra todo, así el Llavero se consulta una
  vez por sesión en lugar de una vez por credencial.
  Si el cifrado no está disponible, **se lanza excepción y el guardado falla con un mensaje visible**;
  nunca se escriben las claves en claro «para que al menos funcione».
  Una configuración cifrada en el otro sistema se marca como ilegible (`CryptoError`), no como texto
  en claro: devolver el churro hexadecimal como si fuera la credencial sería lo peor de todo.
- **Papelera** (`ViewModels/DuplicatesViewModel.cs`). Se intenta por Finder vía `osascript`, que es
  quien lo hace bien: respeta el disco donde vive el archivo —importante, porque una biblioteca de DJ
  suele estar en un disco externo— y deja el «Volver a poner». La primera vez macOS pedirá permiso
  para controlar Finder; si se deniega, se mueve a `~/.Trash` a mano, con nombre libre para no pisar
  lo que ya hubiera allí. **Nunca se borra de verdad**: si ambos caminos fallan, el archivo se queda
  donde está y se informa del error.
- **Instalar Ollama** (`Services/OllamaInstaller.cs`). `brew install ollama` en macOS, winget en
  Windows. `brew` se busca también en `/opt/homebrew/bin` y `/usr/local/bin`, porque no siempre está
  en el PATH que hereda una aplicación de escritorio.
- **Huella acústica** (`Etiquetador.Core/Fingerprint.cs`). Descarga la build **universal** de
  Chromaprint 1.5.1 (vale para Apple Silicon e Intel), con su SHA-256 comprobado igual que el de
  Windows, extrae el `.tar.gz`, valida la cabecera Mach-O y le pone permiso de ejecución — sin eso
  el binario no arranca en Unix. El ejecutable pasa a llamarse `fpcalc`, sin extensión.

## Qué falta

Nada de código conocido. Lo que queda es **comprobarlo en un Mac de verdad**.

## Cómo conseguir el .app

El paquete lo monta `scripts/empaquetar-macos.sh`, que usan tanto la CI de cada commit como la
publicación de una versión: así lo que se prueba y lo que se entrega son exactamente lo mismo. Son
**dos paquetes**, uno por procesador:

| Archivo | Para |
|---|---|
| `BeatTag-macos-arm64.tar.gz` | Apple Silicon (M1 o posterior) |
| `BeatTag-macos-intel.tar.gz` | Mac con procesador Intel |

Para saber cuál hace falta: menú Apple → **Acerca de este Mac**. Si pone «Chip: Apple M…», es Apple
Silicon; si pone «Procesador: … Intel…», es Intel.

Hasta la 1.11.0 era uno solo, universal, y lo esperable es que en Intel no llegara a abrirse (no se
probó en ninguno): `lipo` une los ejecutables y las bibliotecas nativas, pero no las DLL del runtime de
.NET, que también van compiladas para un procesador. Las de ese paquete eran todas de Apple Silicon, y
el runtime no carga las de otro procesador. Por eso `scripts/arrancar-macos.sh` arranca ahora cada
paquete, y el de Intel en un equipo Intel de GitHub (`macos-26-intel`), sin Rosetta.

### Para probarlo uno mismo

En **[Actions](https://github.com/joseramos1999/BeatTag/actions)** → la última ejecución de *CI* en
verde → abajo, en **Artifacts**, descargar **`BeatTag-macos-arm64`** o **`BeatTag-macos-intel`**. Hay
que descomprimir dos veces: GitHub envuelve el artefacto en un `.zip` y dentro está el `.tar.gz` con
el `BeatTag.app`.

Requiere sesión iniciada en GitHub: los artefactos de CI no se descargan de forma anónima ni en un
repositorio público.

### Para pasárselo a otra persona

Empujar una etiqueta `v*` publica una **Release**, y los archivos de una Release **sí tienen enlace
directo, sin cuenta ni sesión**:

```
https://github.com/joseramos1999/BeatTag/releases/latest
```

Ese enlace se puede mandar tal cual. La alternativa, si no se quiere publicar una versión, es
descargar el artefacto de la CI y enviar el `.tar.gz` por el medio que sea: es un archivo normal.

**Por qué `.tar.gz` y no `.zip`:** el zip pierde los permisos de Unix, y sin el bit de ejecución el
`.app` no arranca de ninguna manera.

### La primera vez, Gatekeeper lo bloqueará

La aplicación no está firmada ni notarizada —eso exige cuenta de desarrollador de Apple— y todo lo
descargado llega además en cuarentena. macOS dirá *«no se puede abrir porque Apple no puede
comprobar que no contenga malware»*. Para abrirlo igualmente (con procesador Intel, el archivo es
`BeatTag-macos-intel.tar.gz`):

```bash
tar -xzf BeatTag-macos-arm64.tar.gz
xattr -dr com.apple.quarantine BeatTag.app
open BeatTag.app
```

O, sin el Terminal: intentar abrirla una vez y después ir a **Ajustes del Sistema → Privacidad y
seguridad → Abrir igualmente**. En macOS 14 o anterior también sirve clic derecho sobre `BeatTag.app`
→ **Abrir**; desde macOS 15, Apple ya no deja saltarse el aviso por ahí.

Conviene avisar de esto a quien lo reciba: si no, el aviso de macOS parece que la aplicación está
rota o es peligrosa.

## Lo que la CI no puede comprobar

Un runner no pincha botones, no tiene salida de audio y su sesión no es la de un usuario de verdad.
Se queda fuera:

- que la interfaz se vea y responda bien (menús, tablas, selección múltiple),
- que `afplay` reproduzca de verdad el WAV recortado y se oiga algo por el altavoz,
- que el **Llavero** guarde y devuelva la clave (hace falta una sesión con llavero desbloqueado),
- que **Finder** mueva el archivo a la papelera, incluido el permiso que macOS pide la primera vez,
- que `brew install ollama` termine bien,
- que la descarga de fpcalc se extraiga y **arranque** con el permiso de ejecución que se le pone,
- que Gatekeeper deje abrir el `.app` sin notarizar — dirá *«Apple no puede comprobarlo»* y habrá que
  autorizarlo la primera vez en Ajustes del Sistema → Privacidad y seguridad,
- firmar y notarizar de verdad, que exige cuenta de desarrollador de Apple y un Mac.

Para eso hace falta un Mac delante **una vez, al final**. No para desarrollar, solo para el repaso.
Esa lista es exactamente el guion de esa sesión.

## Decisiones tomadas por el camino

- **Rutas en las pruebas**: `Etiquetador.Tests/Rutas.cs`. Muchas pruebas usaban `@"C:\m\x.mp3"` a
  pelo; en Unix la barra invertida no separa carpetas, así que fallaban por el sistema operativo y
  no por lo que comprobaban. El producto no tenía ese problema.
- **`[WindowsFact]`** y **`[DpapiFact]`**: para reglas que son de Windows de verdad (que `"A: B.mp3"`
  se rechace por parecer una unidad) y para lo que necesita DPAPI. Se marcan como OMITIDAS fuera de
  Windows, nunca como falsamente verdes.
- **Los fallos de los tests se publican como anotaciones** del run: los logs completos de Actions
  exigen permisos de administrador para leerse, y las anotaciones no.
- **`InternalsVisibleTo` de `Etiquetador.App` hacia `Etiquetador.Tests`**: para poder probar en
  directo piezas como el recorte de `AudioPreview` sin tener que hacerlas públicas solo por eso.
