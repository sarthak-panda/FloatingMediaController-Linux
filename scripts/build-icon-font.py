#!/usr/bin/env python3
"""Builds the widget's icon font: the few glyphs it uses from Fluent UI System Icons (MIT), placed at the
code points the Windows app uses with Segoe Fluent Icons, so XAML ported from the main repository keeps its
glyphs ("&#xE768;" is Play on both). Output: src/FloatingMediaController.Linux/Assets/Fonts/FmcIcons.ttf
(a few KB, instead of 2.9 MB for the whole font).

Needs fontTools (pip install fonttools). The source fonts are downloaded from the pinned release below.

    python3 scripts/build-icon-font.py [--regular FILE] [--filled FILE]
"""
import argparse
import os
import sys
import tempfile
import urllib.request

from fontTools import subset
from fontTools.ttLib import TTFont

RELEASE = "1.1.348"  # microsoft/fluentui-system-icons tag
URL = "https://raw.githubusercontent.com/microsoft/fluentui-system-icons/{tag}/fonts/FluentSystemIcons-{style}.ttf"
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(ROOT, "src", "FloatingMediaController.Linux", "Assets", "Fonts", "FmcIcons.ttf")

# Segoe Fluent Icons code point -> (style, Fluent UI System Icons glyph name)
GLYPHS = {
    0xE892: ("Regular", "ic_fluent_previous_20_regular"),        # Previous
    0xE893: ("Regular", "ic_fluent_next_20_regular"),            # Next
    0xE768: ("Regular", "ic_fluent_play_20_regular"),            # Play
    0xE769: ("Regular", "ic_fluent_pause_20_regular"),           # Pause
    0xE717: ("Regular", "ic_fluent_call_20_regular"),            # Phone (call audio)
    0xE767: ("Regular", "ic_fluent_speaker_2_20_regular"),       # Volume
    0xE74F: ("Regular", "ic_fluent_speaker_mute_20_regular"),    # Mute
    0xE7F5: ("Regular", "ic_fluent_speaker_box_20_regular"),     # Speakers (output device)
    0xE713: ("Regular", "ic_fluent_settings_20_regular"),        # Settings
    0xE718: ("Regular", "ic_fluent_pin_off_20_regular"),         # Pin (shown while not pinned: "Pin on top")
    0xE840: ("Regular", "ic_fluent_pin_20_regular"),             # Pinned (as in the Windows screenshots)
    0xE70E: ("Regular", "ic_fluent_chevron_up_20_regular"),      # Collapse
    0xE70D: ("Regular", "ic_fluent_chevron_down_20_regular"),    # Expand
    0xE921: ("Regular", "ic_fluent_subtract_20_regular"),        # Minimize
    0xE8BB: ("Regular", "ic_fluent_dismiss_20_regular"),         # Close
    0xE8D6: ("Regular", "ic_fluent_music_note_2_20_regular"),    # Audio (header)
    0xE72C: ("Regular", "ic_fluent_arrow_clockwise_20_regular"), # Refresh
    0xE73E: ("Regular", "ic_fluent_checkmark_20_regular"),       # Check mark (menus)
    0xE8C8: ("Regular", "ic_fluent_copy_20_regular"),            # Copy (Linux: shortcut command)
    0xE7BA: ("Regular", "ic_fluent_warning_20_regular"),         # Warning (Linux: no per-app volume)
}


def load(path, style):
    if path is None:
        path = os.path.join(tempfile.gettempdir(), f"FluentSystemIcons-{style}-{RELEASE}.ttf")
        if not os.path.exists(path):
            urllib.request.urlretrieve(URL.format(tag=RELEASE, style=style), path)
    return TTFont(path)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--regular")
    ap.add_argument("--filled")
    ap.add_argument("--out", default=OUT)
    args = ap.parse_args()

    base = load(args.regular, "Regular")
    filled = load(args.filled, "Filled") if any(style == "Filled" for style, _ in GLYPHS.values()) else None
    if filled is not None and base["head"].unitsPerEm != filled["head"].unitsPerEm:
        sys.exit("the two fonts use different units per em")

    # Copy the filled glyphs into the regular font under their own names.
    glyf = base["glyf"]
    for style, name in GLYPHS.values():
        if style == "Filled" and name not in glyf:
            glyf[name] = filled["glyf"][name]  # also appends the name to the glyph order
            base["hmtx"][name] = filled["hmtx"][name]
    order = list(glyf.glyphOrder)
    base.setGlyphOrder(order)

    known = set(order)
    missing = [n for _, n in GLYPHS.values() if n not in known]
    if missing:
        sys.exit("glyphs not found: " + ", ".join(missing))

    # Only our code points, mapped to the Fluent glyphs.
    for table in base["cmap"].tables:
        if table.isUnicode():
            table.cmap = {cp: name for cp, (_, name) in GLYPHS.items()}
    base["cmap"].tables = [t for t in base["cmap"].tables if t.isUnicode()]

    options = subset.Options()
    options.layout_features = []
    options.name_IDs = []
    options.notdef_outline = True
    sub = subset.Subsetter(options)
    sub.populate(unicodes=GLYPHS.keys())
    sub.subset(base)

    family = "FMC Icons"
    names = base["name"]
    names.names = []
    for nid, text in {0: "Glyphs from Fluent UI System Icons, Copyright (c) 2020 Microsoft Corporation, MIT licence",
                      1: family, 2: "Regular", 3: family + " Regular", 4: family + " Regular",
                      5: "Version " + RELEASE, 6: "FMCIcons-Regular"}.items():
        names.setName(text, nid, 3, 1, 0x409)
        names.setName(text, nid, 1, 0, 0)

    os.makedirs(os.path.dirname(args.out), exist_ok=True)
    base.save(args.out)
    print(f"{args.out}: {len(GLYPHS)} glyphs, {os.path.getsize(args.out)} bytes")


if __name__ == "__main__":
    main()
