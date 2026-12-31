# Reo Watch

Aufnahmen eines Reolink-NVR unter Ubuntu ansehen, mit Detection-Markern auf der Timeline.

    dotnet run --project src/ReoWatch

Braucht das .NET-10-SDK und GStreamer (`gstreamer1.0-plugins-base`, `-good`, für H.264/H.265 z. B. `gstreamer1.0-libav`).
Am NVR müssen HTTPS (443) oder HTTP (80) und der Medienport (9000) erreichbar sein.

| Taste | Funktion |
| --- | --- |
| Leertaste | Wiedergabe / Pause |
| ← / → | 10 Sekunden zurück / vor |
| P / N | voriges / nächstes Ereignis |
| I / O | Start / Ende des Exportbereichs setzen |
| M | Ton an / aus |
| F, Doppelklick | Vollbild |

Timeline: Klick springt, Mausrad zoomt, Ziehen verschiebt. Umschalt+Ziehen wählt einen Exportbereich, die gelben Ränder lassen sich ziehen.

Clips werden in Originalqualität ohne Neukodierung als MP4 gespeichert. Sie beginnen deshalb am letzten Keyframe vor dem
gewählten Start, also etwas früher. Aufnahmelücken im Bereich werden herausgekürzt.

Kameras, Kalender und Aufnahmezeiten kommen aus der JSON-API. Ereignisse mit genauer Zeit und das Video gibt es nur über
Reolinks Baichuan-Protokoll auf dem Medienport; Vorlage dafür war [reolink_aio](https://github.com/starkillerOG/reolink_aio).

## Lizenz

[MIT](LICENSE). Verwendung, Änderung und Weitergabe sind erlaubt, solange der Copyright-Vermerk mit dem Verweis auf das
Original-Repository https://github.com/BernhardPollerspoeck/reo.watch erhalten bleibt.
Hinweise zu Drittanbietern: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Inoffizielles Projekt, nicht mit Reolink verbunden.
