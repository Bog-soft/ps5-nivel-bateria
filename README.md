# PlayStation-Battery-MonitorW11

Widget de escritorio para Windows que muestra el porcentaje de batería de los mandos de PS4 y PS5 (DualSense, DualSense Edge y DualShock 4) conectados por USB o Bluetooth.

Estética inspirada en PlayStation 5 (halo azul, barra de luz inferior, símbolos PS, tema oscuro «Medianoche») y en MacBook / Apple / macOS (tarjetas de cristal, tipografía Segoe UI Variable Display si está instalada, tema claro «Plata»). Un solo archivo C# y sin dependencias externas (.NET Framework 4.x).

## Capturas

![Tema Medianoche](Complemento/capturas/midnight_demo.png)
![Tema Plata](Complemento/capturas/silver_demo.png)
![Estado vacío](Complemento/capturas/midnight_empty.png)
![Selector de color](Complemento/capturas/midnight_picker.png)
![Con mando real](Complemento/capturas/midnight_live.png)

Más capturas en `Complemento\capturas\`:

![Tema Medianoche con 4 mandos](Complemento/capturas/midnight_full.png)
![Tema Plata con 4 mandos](Complemento/capturas/silver_full.png)
![Estado vacío en tema Plata](Complemento/capturas/silver_empty.png)
![Selector de color en tema Plata](Complemento/capturas/silver_picker.png)
![Pulsación larga del botón de apagado (Medianoche)](Complemento/capturas/midnight_hold.png)
![Explosión del botón de apagado (Medianoche)](Complemento/capturas/midnight_explode.png)
![Pulsación larga del botón de apagado (Plata)](Complemento/capturas/silver_hold.png)
![Explosión del botón de apagado (Plata)](Complemento/capturas/silver_explode.png)
![Descripciones del menú contextual](Complemento/capturas/menu_tooltips.png)

## Características

- Detecta mandos **DualSense**, **DualSense Edge** y **DualShock 4** por **USB y Bluetooth**.
- Muestra el **% de batería** y el **estado** de cada mando: descargando, cargando o cargado.
- Dos temas intercambiables al instante: **Medianoche** (PS5, oscuro) y **Plata** (MacBook/Apple, claro).
- **Color por mando**: la MAC permite reconocer el mismo mando por USB y Bluetooth y recordar su color.
- **Posición recordada** del widget entre sesiones.
- **Selector de color** para personalizar cada mando.
- **Apagado rápido** del mando desde su propia ficha (solo si tiene conexión Bluetooth): pulsa y mantén ~0,8 s; el botón se hincha, explota y apaga el mando.
- **Iniciar con Windows**: arranque automático opcional desde el menú contextual.
- Sin instalación ni dependencias: solo .NET Framework 4.x (`System.Windows.Forms`, `System.Drawing` y `Microsoft.Win32`).
- **Un solo archivo C#**: `Complemento/NivelBateriaPS.cs`.
- Icono propio en la aplicación y en la bandeja del sistema, con menú contextual y autoprueba integrada.

## Uso

Ejecuta `NivelBateriaPS.exe`. El widget aparece abajo a la derecha y muestra una ficha por mando conectado.

- **Arrastrar** el widget con el ratón para moverlo; la posición se recuerda en `%APPDATA%\NivelBateriaPS\widget-position.txt`.
- **Clic** (sin arrastrar) sobre el widget lo oculta; **doble clic** en el icono de la bandeja lo vuelve a mostrar.
- **Botón de apagado rápido**: cada ficha con conexión Bluetooth muestra a la derecha un botón circular con el símbolo de encendido (las fichas solo USB no lo muestran). Mantenlo pulsado ~0,8 s: el botón se hincha con un anillo de progreso, explota y apaga el mando; si lo sueltas antes se cancela. No hay diálogo de confirmación ni mensaje posterior (solo se registra en `%TEMP%\NivelBateriaPS.log`) y la ficha desaparece sola cuando el mando se apaga. Pulsar este botón no arrastra ni oculta el widget.
- **Clic derecho** sobre el widget o en la bandeja abre el menú contextual (pasa el ratón por cada opción para ver su descripción):
  - Mostrar / ocultar
  - Color del mando
  - Abrir ajustes de Bluetooth
  - Tema claro (Plata)
  - Iniciar con Windows
  - Salir
- **Iniciar con Windows**: al marcarlo se añade la app a `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (valor `NivelBateriaPS`) con la ruta del ejecutable entrecomillada y arranca con Windows; al desmarcarlo se elimina. En modo demo el ítem está deshabilitado para no escribir en el registro.
- Los datos se guardan en `%APPDATA%\NivelBateriaPS\`: `controller-colors.txt` (colores), `widget-position.txt` (posición) y `theme.txt` (tema).
- Registro de depuración en `%TEMP%\NivelBateriaPS.log`.

## Apagado rápido

Cada ficha con conexión Bluetooth (o «USB + Bluetooth») muestra un botón circular con el símbolo de encendido en la fila de estado; las fichas conectadas solo por USB no lo muestran.

- **Mantener pulsado ~0,8 s**: el botón se hincha, se tiñe de rojo y dibuja un anillo de progreso. Al completar la pulsación el botón **explota** (anillo expansivo, flash y partículas durante 450 ms) y se apaga el mando.
- **Soltar antes de tiempo** (o sacar el puntero del botón) cancela el apagado: no se apaga nada.
- **Sin diálogo de confirmación ni mensaje posterior**: el resultado solo se registra en `%TEMP%\NivelBateriaPS.log` (líneas `Apagar mando: ...`).

Cómo se apaga el mando:

- **DualSense / DualSense Edge por Bluetooth**: envía el feature report `0x08` («Bluetooth control») de 47 bytes: `[0] = 0x08`, `[1] = 0x02` (apagado) y `CRC32` en los bytes `43..46` en little-endian (semilla `0x53` + bytes `0..42`, complemento final; para este paquete el CRC es `0x74E22FD1` → `D1 2F E2 74`), resto a 0. El buffer mide `max(47, FeatureReportByteLength)` con tope 4096. Si el feature report falla, se usa la desconexión Bluetooth como respaldo.
- **DualShock 4 por Bluetooth**: pide a la radio Bluetooth de Windows que suelte el enlace con `IOCTL_BTH_DISCONNECT_DEVICE` (`0x41000C`), pasando la MAC del mando como entero de 48 bits (`1C:96:5A:A4:AA:22` → `0x1C965AA4AA22`). Al desconectarse el enlace, el mando se apaga.

Tras el apagado, el lector HID recibe error y la ficha desaparece del widget. El mando vuelve a aparecer cuando se enciende y reconecta.

En modo demo no se toca HID: la animación y el apagado se simulan y solo se escribe `Apagar mando (demo): <mando> - no se apaga ningun mando real` en el registro (la ficha permanece para poder ver la explosión).

## Compilar

Desde la raíz del repositorio, con el compilador de C# de .NET Framework 4.x:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /win32icon:Complemento\PS5.ico /resource:Complemento\PS5.ico,PS5.ico /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /out:NivelBateriaPS.exe Complemento\NivelBateriaPS.cs
```

`/win32icon` y `/resource` apuntan a `Complemento\PS5.ico` y son necesarios para el icono de la bandeja y el dibujo del mando del estado vacío.

## Pruebas

```
NivelBateriaPS.exe --test                    # Autoprueba (35 pruebas; termina con AUTOPRUEBA OK)
NivelBateriaPS.exe --list                    # Diagnóstico de interfaces HID Sony detectadas
NivelBateriaPS.exe --demo                    # 3 mandos sintéticos
NivelBateriaPS.exe --demo=full               # 4 mandos sintéticos
NivelBateriaPS.exe --demo=empty              # Estado vacío («Esperando tu mando»)
NivelBateriaPS.exe --demo=picker             # Abre el selector de color al arrancar
NivelBateriaPS.exe --demo=power              # 1 mando sintético y animación de pulsación larga automática
NivelBateriaPS.exe --theme=midnight|silver   # Fuerza el tema en memoria (no lo guarda)
```

Se pueden combinar, por ejemplo: `NivelBateriaPS.exe --demo=full --theme=silver`.

Los modos demo no tocan HID, no arrancan el sondeo y no escriben nada en `%APPDATA%\NivelBateriaPS`.

## Estructura

| Archivo | Descripción |
| --- | --- |
| `Complemento/NivelBateriaPS.cs` | Fuente completo en C# (sin dependencias externas). |
| `NivelBateriaPS.exe` | Aplicación compilada lista para ejecutar (raíz). |
| `Complemento/PS5.ico` | Icono de la aplicación, de la bandeja y del estado vacío. |
| `Complemento/LEEME.txt` | Notas de uso en texto plano. |
| `README.md` | Esta documentación. |
| `Complemento\capturas\` | Capturas de pantalla de los temas y estados. |

## Limitaciones

- **PIDs Sony**: solo se detectan mandos Sony (VID 054C); los mandos de terceros con otro PID no se detectan.
- **DPI**: aware del DPI del sistema (nítido en el monitor principal); en monitores con DPI distinto al principal Windows puede escalar el widget por bitmap.
- **Bluetooth extendido**: el mando debe enviar el reporte extendido (0x31 en DualSense, 0x11 en DualShock 4). Si llega el reporte simple (0x01), la app vuelve a pedir el extendido cada 2 s.
- **Hardware probado**: DualShock 4 por Bluetooth en Windows 11 (PID 05C4), incluido el apagado rápido por desconexión Bluetooth (`IOCTL_BTH_DISCONNECT_DEVICE`): la interfaz HID desaparece y la ficha se retira del widget.
- **Pendiente de prueba en vivo con mando PS5**: no hay ningún DualSense/DualSense Edge físico en esta máquina. Las rutas PS5 (PID `0x0CE6` DualSense y `0x0DF2` DualSense Edge, parser de batería, etiquetado de conexión Bluetooth, MAC por padre BTHENUM/feature 0x09 y apagado por feature report 0x08 con CRC32) están cubiertas por código y autopruebas sintéticas (`--test`); la prueba en vivo queda pendiente de que se conecte un DualSense/Edge. DualShock 4 por USB tampoco se ha probado con hardware real.
- **Mismo usuario de Windows**: el apagado rápido por Bluetooth usa la radio Bluetooth de la sesión del usuario que ejecuta la aplicación, así que el mando debe estar emparejado y conectado por Bluetooth en ese mismo usuario de Windows. Los mandos conectados solo por USB no muestran el botón de apagado.
- **Requisitos**: Windows con .NET Framework 4.x (incluido en Windows 10/11).

## Windows SmartScreen

Windows SmartScreen may show a warning the first time you run the .exe because it is not code-signed; choose **More info -> Run anyway**. The full source code is available to review in `Complemento/NivelBateriaPS.cs`.

SHA256 of `NivelBateriaPS.exe` (v1.1): `654A2CD7945761B9605CD371533FC358BE98E71A8A82CA65F44F2D2790DCEAFD`

## License

[MIT](LICENSE)

## Acknowledgements

This project was built with the help of **OpenCode** (open-source AI coding agent by Anomaly, [opencode.ai](https://opencode.ai), provided via OpenCode Go) and the following models served through OpenCode Go:

- **Hy4.1 Flash** (`opencode-go/hy4-flash`) — Hunyuan / Tencent — orchestration.
- **DeepSeek V4.1 Flash 1214** (`opencode-go/deepseek-v4.1-flash`) — DeepSeek — implementation.
- **SubQ Savant 1.5** (`opencode-go/subq-savant-1.5`) — SubQ — implementation.

Thanks to the OpenCode team and the teams behind these models.

---

## Agradecimientos

Este proyecto se construyó con la ayuda de **OpenCode** (agente de programación con IA de código abierto, [opencode.ai](https://opencode.ai), de Anomaly, proporcionado a través de OpenCode Go) y los siguientes modelos servidos mediante OpenCode Go:

- **Hy4.1 Flash** (`opencode-go/hy4-flash`) — Hunyuan / Tencent — coordinación.
- **DeepSeek V4.1 Flash 1214** (`opencode-go/deepseek-v4.1-flash`) — DeepSeek — implementación.
- **SubQ Savant 1.5** (`opencode-go/subq-savant-1.5`) — SubQ — implementación.

Gracias al equipo de OpenCode y a los equipos detrás de estos modelos.
