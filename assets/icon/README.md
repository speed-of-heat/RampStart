# Icon

Original artwork of an A/M32A-60-style ground start cart ("huffer") on a coloured tile: hose coils on top, red body stripes, and the yellow caution fuel tank between the wheels.

* `huffer.svg.tmpl`: full drawing, used at 32 px and above
* `huffer-small.svg.tmpl`: simplified drawing for 16–24 px (one red stripe and the yellow tank; no hose loop or tow ring)

`{BG}` is the tile colour for each tray state:

| State | Colour |
|---|---|
| idle | `#606870` |
| pre-flight / launching / waiting | `#D68C14` |
| in flight | `#28A046` |
| post-flight / restoring | `#2E6EC8` |

The generated multi-size `.ico` files (16, 20, 24, 32, 48 and 256 px) are in `src/RampStart.App/Icons`. The idle one is also `src/RampStart.App/RampStart.ico`, the exe icon.
