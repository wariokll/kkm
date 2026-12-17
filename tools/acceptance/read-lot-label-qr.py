#!/usr/bin/env python3
"""Verify the exact code in a generated local LOT1 SVG using an independent QR decoder."""
import argparse
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree

from PIL import Image
import zxingcpp


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("label", type=Path)
    parser.add_argument("expected_code", type=Path, help="authoritative fixture server code, separate from the label")
    args = parser.parse_args()
    expected = args.expected_code.read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"LOT1:[0-9a-f]{32}:[1-9][0-9]{0,18}", expected):
        parser.error("not a canonical fixture LOT1 code")
    payload = args.label.read_bytes()
    if len(payload) > 65536 or b"<!" in payload:
        parser.error("expected a small generated SVG without a document declaration")
    root = ElementTree.fromstring(payload)
    svg = "{http://www.w3.org/2000/svg}"
    elements = {"svg", "title", "desc", "rect", "text", "g", "path"}
    for node in root.iter():
        if not node.tag.startswith(svg) or node.tag.removeprefix(svg) not in elements:
            parser.error("not a standalone generated label")
        if any(name.lower().startswith("on") or name.rsplit("}", 1)[-1] in {"src", "href", "style"} for name in node.attrib):
            parser.error("unexpected active SVG content")
    if root.tag != svg + "svg":
        parser.error("label is not SVG")
    command = shutil.which("inkscape")
    if command is None:
        parser.error("Inkscape is required to rasterize the actual label")
    with tempfile.TemporaryDirectory(prefix="decode-lot-label-") as directory:
        for density in (150, 300):
            rendered = Path(directory) / "label.png"
            subprocess.run([command, "--export-type=png", f"--export-dpi={density}",
                            f"--export-filename={rendered}", str(args.label.resolve())], check=True, timeout=15)
            with Image.open(rendered) as image:
                symbols = zxingcpp.read_barcodes(image.convert("RGB"), formats=zxingcpp.BarcodeFormat.QRCode)
            if len(symbols) != 1 or symbols[0].text != expected:
                raise RuntimeError(f"Expected one exact LOT1 QR at {density} dpi; decoded {len(symbols)}.")
    print("Actual SVG rasterized at 150 and 300 dpi; independent ZXing-C++ recovered the exact fixture server code.")


if __name__ == "__main__":
    main()
