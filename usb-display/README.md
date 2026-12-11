# PhoneBox USB Display (`usb-display`)

Adaptación de **PhoneBox** para pantallas USB IPS de 3.5" tipo **Turing Smart Screen / TURZX** (`VID_1A86:PID_5722` / `USB35INCHIPSV2` sobre puerto serie COM).

## Modos disponibles

1. **Panel PhoneBox (`panel`)**:
   Renderiza el panel web de PhoneBox (`http://127.0.0.1:8765/panel/?device=usbscreen`) con Microsoft Edge en modo headless (CDP) y envía actualizaciones diferenciales RGB565 por bloques de 16×16 píxeles a la pantalla USB.
   Puedes personalizar los widgets y páginas desde el editor visual de PhoneBox en <http://127.0.0.1:8765>.

2. **Pantalla Extra / Espejo de Monitor (`monitor`)**:
   Captura cualquier monitor de Windows (incluido un monitor virtual como *Parsec Virtual Display Adapter*) y lo retransmite a la pantalla USB.

## Uso rápido

```powershell
.\start-usb-display.ps1 -OpenControlUi
```

Panel de control local del adaptador: <http://127.0.0.1:8766>

### Opciones CLI de `bridge.py`

```powershell
python usb-display\bridge.py --mode panel --orientation landscape --brightness 85 --fps 4
python usb-display\bridge.py --mode monitor --monitor 2 --fps 8
python usb-display\bridge.py --probe
```
