#!/usr/bin/env python3
"""Insert the screenshot gallery (BBCode [img]) into stage/About/About.xml.

Steam Workshop has no separate gallery: extra images must be embedded in the
description. This script builds the block from gallery/BBCode.txt, replaces the
{{URLn}} placeholders with real URLs and appends the block to <Description>.
It is idempotent: an existing gallery block is removed first.

Usage:
    python apply-gallery.py https://raw.githubusercontent.com/<user>/<repo>/main/fieldpad/ru
"""
import os
import re
import sys
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
ABOUT = os.path.join(ROOT, "stage", "About", "About.xml")
TEMPLATE = os.path.join(HERE, "BBCode.txt")
FILES = [
    "01-sensor-atmos.png",
    "02-start-menu.png",
    "03-suit-hud.png",
    "04-contracts.png",
]
MARK = "[h2]Скриншоты / Screenshots[/h2]"


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    base = sys.argv[1].rstrip("/")

    tpl = open(TEMPLATE, encoding="utf-8").read()
    # keep only the BBCode part, drop the leading "#" comments
    body = "\n".join(l for l in tpl.splitlines() if not l.startswith("#")).strip()
    for i, name in enumerate(FILES, start=1):
        body = body.replace("{{URL%d}}" % i, base + "/" + name)
    if "{{URL" in body:
        sys.exit("placeholders left in template, check BBCode.txt")

    ET.register_namespace("", "")
    tree = ET.parse(ABOUT)
    root = tree.getroot()
    ns = root.tag.split("}")[0] + "}" if root.tag.startswith("{") else ""
    el = root.find(ns + "Description")
    desc = el.text or ""
    desc = re.split(re.escape(MARK), desc)[0].rstrip()
    el.text = desc + "\n\n" + body
    tree.write(ABOUT, encoding="utf-8", xml_declaration=True)

    # ET drops the xsi/xsd declarations the game's About.xml normally carries
    s = open(ABOUT, encoding="utf-8").read()
    if "<ModMetadata>" in s:
        s = s.replace(
            "<ModMetadata>",
            '<ModMetadata xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">',
            1,
        )
        open(ABOUT, "w", encoding="utf-8", newline="\r\n").write(s)

    print("gallery inserted from", base)
    print("description length:", len(ET.parse(ABOUT).getroot().find(ns + "Description").text))


if __name__ == "__main__":
    main()
