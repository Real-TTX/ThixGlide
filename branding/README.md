# ThixGlide – Logo

Ein Monitor links, ein Notebook rechts – und der Mauszeiger, der auf einer gepunkteten Bahn über die Lücke hinübergleitet. Ultramarin-Kachel,
weiße Bildschirme, ein cyanfarbener Zeiger als das, was sich bewegt.

| Farbe | Wert | Einsatz |
|---|---|---|
| Akzent | **#1418F0** | App-Akzent (Ultramarin), weißer Text darauf 8,5 : 1; zu den anderen Thix-Apps im OKLab-Abstand ≥ 0,10 (MatDesign IDENT-04) |
| Kachel-Verlauf | **#5B6BFF → #0B10B0** | Kachel |
| Bildschirm | **#FFFFFF**, Fläche **#E8ECFF → #C9D1FF** | Monitor und Notebook |
| Zeiger | **#38E1FF**, Rand **#0A0F7A** | der Mauszeiger |
| Bahn | **#0B10B0** (55 %) | die gepunktete Spur über die Lücke |

| Datei | Detailstufe | Einsatz |
|---|---|---|
| `logo-icon.svg` | voll (ab 48 px): Monitor mit Fuß, Notebook mit Tastatur, gepunktete Bahn, Zeiger mit Rand | App-Icon (Windows-.ico ab 48 px, macOS-.icns), Fenster, Über-Seite |
| `logo-small.svg` | reduziert (16–32 px): zwei schlichte Bildschirme, großer Zeiger dazwischen, keine Bahn, Kachel randlos | Favicon, kleine .ico-Größen, Infobereich |
| `logo-tray.svg` | einfarbig, ohne Kachel: der Zeiger mit zwei Bewegungslinien | macOS-Menüleiste (Template-Bild, das System färbt es) |
| `logo-cloud.svg` | voll, randlose Kachel mit Wolke | Kachel für Startbildschirme und die MatCloud (auch „maskable“): `png/thixglide-cloud-*.png` |
| `logo-full.svg` | Icon und Wortmarke „Thix**Glide**“ | README, Kopfzeilen, Über-Seiten |

`png/` enthält alle gerenderten Größen. Nach jeder Änderung an einer SVG neu erzeugen:

```
cd tools && npm install && node render-icons.js
```

Das Skript rendert headless (unter Windows mit Playwrights eigener Headless-Shell, sonst mit Edge) und schreibt zusätzlich
`src/ThixGlide/Assets/*`: `thixglide.ico`, die Tray-Icons und die Logos. Die macOS-Varianten `png/thixglide-mac-*.png` lassen den Rand frei, den
Apple um die Kachel verlangt; `scripts/package-macos.sh` baut daraus das `.icns`. Das Logo liegt außerdem in der MatCloud unter
`src/MatCloud/wwwroot/img/apps/thixglide*`.
