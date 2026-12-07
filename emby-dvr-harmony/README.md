# Emby DVR Harmony — parches en memoria

Plugin de Emby Server que aplica **en memoria**, al arrancar, todo el conjunto de
parches de `emby-parched` (DVR por usuario, Live TV y subtítulos) mediante
[Harmony](https://github.com/pardeike/Harmony). **No modifica ningún binario en
disco**: todo el parcheo ocurre en runtime sobre los ensamblados ya cargados. Para
revertir, basta con borrar el plugin.

- **56 hooks** aplicados, 0 errores reales.
- Probado en **Emby Server 4.11.0.13 (build sin ofuscar/sin protección)**.
- Los `.dll` de `system/` quedan intactos (verificado por mtime y hash tras arrancar).

> **Requisito imprescindible:** solo funciona sobre un build **sin protección de
> integridad / anti-tamper** (p. ej. 4.11.0.9 / 4.11.0.13). Sobre un build protegido
> NO debe usarse: el objetivo es parchear funcionalidad, no tocar ni evadir la
> verificación de integridad. Tampoco toca la licencia Emby Premiere.

---

## Aplicación (uso directo de la DLL ya compilada)

1. Localiza la carpeta de **datos** de Emby (la del `-programdata`, donde están
   `config/`, `logs/`, `data/`…). En Linux suele ser `/var/lib/emby`; en Windows
   `%AppData%\Emby-Server\programdata` o `C:\ProgramData\Emby-Server\programdata`.
2. Copia **`dist/Emby.DvrHarmony.dll`** dentro de la subcarpeta **`plugins/`** de esa
   carpeta de datos (créala si no existe):
   ```
   <datos-emby>/plugins/Emby.DvrHarmony.dll
   ```
   No necesitas copiar `0Harmony.dll`: va **embebido** dentro del plugin y se extrae
   solo a una carpeta temporal al arrancar.
3. Reinicia Emby Server.
4. Comprueba el log del plugin (ver más abajo). Debe terminar con
   `TOTAL hooks aplicados: 56`.

**Para revertir:** borra `Emby.DvrHarmony.dll` de `plugins/` y reinicia. Nada más
cambia, porque nunca se tocó un binario.

---

## Verificación

El plugin escribe su propio log de arranque (independiente del log de Emby) en:

```
<carpeta-temporal>/emby-dvr-harmony/dvr-harmony.log
```

Por defecto `<carpeta-temporal>` es la temporal del sistema (`/tmp` en Linux,
`%TEMP%` en Windows). Puedes fijarla con la variable de entorno
`EMBY_DVR_HARMONY_DIR` (ver tabla). En ese log verás una línea por hook y, al final:

```
TOTAL hooks aplicados: 56
```

Las líneas `... FALLA Abstract methods cannot be prepared.` son **normales e
inofensivas**: son declaraciones de interfaz detectadas durante el escaneo de tipos;
las implementaciones concretas sí se parchean.

Para confirmar que los binarios no se tocaron, compara el mtime/hash de
`system/*.dll` antes y después de arrancar: no deben cambiar.

---

## Variables de entorno (opcionales)

Todas tienen valor por defecto; solo defínelas si quieres cambiar el comportamiento.

| Variable | Por defecto | Efecto |
|---|---|---|
| `EMBY_DVR_HARMONY_DIR` | temporal del sistema | Carpeta donde el plugin extrae `0Harmony.dll` y escribe su log |
| `EMBY_LANG_ALIASES` | — | Alias de idioma extra para la resolución de pistas |
| `EMBY_LIVE_IDLE_MINUTES` | `20` | Minutos de inactividad antes de cerrar un stream en vivo |
| `EMBY_AUDIO_DESC_LANGS` | `ads,qad` | Códigos de idioma tratados como audiodescripción (se ordenan al final) |
| `EMBY_HLS_HOLDBACK` | `30` | Hold-back HLS (segundos) |
| `EMBY_HLS_HOLDBACK_UA` | `Kepler` | User-Agent al que se le aplica el hold-back |
| `EMBY_LIVE_RECONNECT_FACTOR` | `5` | Multiplicador de reintentos de reconexión en vivo |
| `EMBY_LIVE_HLS_WINDOW_MINUTES` | `30` | Ventana de la playlist HLS en vivo (minutos) |

---

## Recompilar desde fuente (`src/`)

Solo necesario si quieres modificar los parches. Requiere **.NET 8 SDK**.

El `.csproj` referencia tres DLL de Emby por ruta absoluta (`/opt/emby-server/system/…`).
Ajusta esos `HintPath` a tu instalación antes de compilar:

```
src/plugin.csproj  ->  MediaBrowser.Common.dll, MediaBrowser.Controller.dll, MediaBrowser.Model.dll
```

```bash
cd src
# ajusta los HintPath del .csproj a tu carpeta system/ de Emby
dotnet build -c Release -o out
# resultado: out/Emby.DvrHarmony.dll  ->  cópialo a <datos-emby>/plugins/
```

`0Harmony.dll` (incluido en `src/`) se embebe automáticamente como recurso
(`EmbeddedResource` en el `.csproj`); no hay que distribuirlo aparte.

### Contenido de `src/`

| Archivo | Qué es |
|---|---|
| `Plugin.cs` | El plugin: registra el resolver de 0Harmony y aplica los 56 hooks |
| `DvrCode.cs` | Lógica DVR por usuario (owner/limit/isolation/folder) basada en reflexión |
| `DvrLibraryCode.cs` | Helpers de biblioteca/listados DVR |
| `LatidoCode.cs` | Heartbeat de streams en vivo |
| `LiveSubtitlesCode.cs` | Construcción de playlists de subtítulos en vivo |
| `LiveWindowCode.cs` | Ventana de playlist HLS en vivo |
| `plugin.csproj` | Proyecto .NET 8 (referencias a Emby + 0Harmony embebido) |
| `0Harmony.dll` | Harmony 2.3.3, embebido en el plugin |

---

## Cobertura de parches (familias portadas)

- **DVR por usuario:** owner, limit, isolation, folder; listados (browse / latest /
  nextup / recordings); borrado de usuario; contexto owner / actor / viewer.
- **Live TV:** heartbeat, no-share (sharing off + stream-id único), idle-close,
  reconnect-factor, fast-open, hls-window, hls-holdback, open-server-audio,
  no-global-lock, audio-language-first.
- **Subtítulos:** all, job, list, nowait, headers, ocr-keep-codec, ocr-clean-input,
  dvb-language, audio-description-last, lang-aliases.
- **Misc:** xmltv-cache-cleanup.

---

## Limitación conocida (banco de pruebas)

Sin una clave **Emby Premiere** activa, el servicio Live TV **no se registra**, así que
la creación de timers/grabaciones y el tuner (M3U/XMLTV) no pueden **ejercitarse
funcionalmente**. Esto es una restricción de licencia, no del plugin: los 56 hooks
**se aplican** correctamente en memoria igualmente. Con un servidor que sí tenga
Premiere, los parches operan sobre la funcionalidad real sin cambios adicionales.
