"""Builds the user guide: docs/user-guide/source.html becomes Cuepoint-User-Guide.html and Cuepoint-User-Guide.pdf.

It fills in the contents (from each chapter's h1 and its sections' h2) and the index (from data-ix attributes: "Term"
or "Term!Subterm", several separated by ";"), prints the page with Microsoft Edge or Chrome to find which page each
lands on, then writes the page numbers in and prints it again, until they settle.

Its pictures are in docs/user-guide/images, taken by the app itself (Cuepoint --guide) on made-up songs. --capture
takes them again first, as the app is now; it needs the .NET SDK, as building the app does, and Pillow.

    python tools/build_user_guide.py [--capture] [--browser PATH]

Each picture is printed at 0.15 mm a pixel, or its data-scale, no wider than the page or taller than 150 mm.

Needs Python 3.8+ and pypdf (pip install pypdf).
"""

import argparse
import html
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
from collections import defaultdict
from pathlib import Path

from pypdf import PdfReader

ROOT = Path(__file__).resolve().parent.parent
GUIDE = ROOT / "docs" / "user-guide"
SOURCE = GUIDE / "source.html"
BUILT_HTML = GUIDE / "Cuepoint-User-Guide.html"
BUILT_PDF = GUIDE / "Cuepoint-User-Guide.pdf"
IMAGES = GUIDE / "images"

# The page's text width and the tallest a picture's printed, in millimetres, and how big a pixel is printed.
TEXT_WIDTH = 174
TALLEST = 150
SCALE = 0.15

BROWSERS = [
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Google\Chrome\Application\chrome.exe",
    "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
]


def version():
    project = (ROOT / "Cuepoint" / "Cuepoint.csproj").read_text(encoding="utf-8")
    found = re.search(r"<Version>([^<]+)</Version>", project)
    return found.group(1) if found else ""


def capture():
    """Takes the guide's pictures from the app, as it's built now, into docs/user-guide/images."""
    from PIL import Image

    with tempfile.TemporaryDirectory() as shots:
        subprocess.run(
            ["dotnet", "run", "--project", str(ROOT / "Cuepoint"), "-c", "Release", "--", "--guide", shots],
            check=True,
            timeout=1200,
        )
        taken = sorted(Path(shots).glob("*.png"))
        if not taken:
            sys.exit("The app took no pictures")
        IMAGES.mkdir(exist_ok=True)
        for old in IMAGES.glob("*.png"):
            old.unlink()
        for shot in taken:
            shutil.copy(shot, IMAGES / shot.name)
    # The title bar's too long and thin to read at the page's width, so it's shown in two halves.
    bar = Image.open(IMAGES / "title-bar.png")
    half = bar.width // 2
    bar.crop((0, 0, half, bar.height)).save(IMAGES / "title-bar-left.png")
    bar.crop((half, 0, bar.width, bar.height)).save(IMAGES / "title-bar-right.png")
    print(f"Took {len(taken)} pictures into {IMAGES.relative_to(ROOT)}")


def png_size(path):
    with open(path, "rb") as file:
        header = file.read(24)
    return struct.unpack(">II", header[16:24])


def size_pictures(source):
    """Gives each picture from images/ without a style its printed width."""

    def sized(match):
        tag = match.group(0)
        # The cover's picture is laid out by the cover's own style.
        if "style=" in tag or "cover-shot" in tag:
            return tag
        path = GUIDE / match.group(1)
        if not path.exists():
            print(f"No picture {match.group(1)}", file=sys.stderr)
            return tag
        width, height = png_size(path)
        scale = float(re.search(r'data-scale="([\d.]+)"', tag).group(1)) if "data-scale=" in tag else SCALE
        mm = min(width * scale, TEXT_WIDTH, TALLEST * width / height)
        return tag[:-1] + f' style="width:{mm:.1f}mm">'

    return re.sub(r'<img [^>]*src="(images/[^"]+\.png)"[^>]*>', sized, source)


def strip_tags(text):
    return html.unescape(re.sub(r"<[^>]+>", "", text)).strip()


def tag_index_entries(source):
    """Gives every element with data-ix an id, and returns the source and the (term, subterm, id) entries."""
    entries = []
    counter = [0]

    def give_id(match):
        tag, attributes = match.group(1), match.group(2)
        found = re.search(r'\sid="([^"]+)"', attributes)
        if found:
            anchor = found.group(1)
        else:
            counter[0] += 1
            anchor = f"ix-{counter[0]}"
            attributes += f' id="{anchor}"'
        terms = re.search(r'\sdata-ix="([^"]*)"', attributes).group(1)
        for term in html.unescape(terms).split(";"):
            term = term.strip()
            if term:
                main, _, sub = term.partition("!")
                entries.append((main.strip(), sub.strip(), anchor))
        return f"<{tag}{attributes}>"

    source = re.sub(r"<(\w+)((?:\s[^>]*?)?\sdata-ix=\"[^\"]*\"[^>]*?)>", give_id, source)
    return source, entries


def outline(source):
    """The chapters, as (number, title, id, [(number, title, id)]), in order."""
    chapters = []
    pattern = re.compile(r'<section class="chapter" id="([^"]+)">\s*<h1>(.*?)</h1>|<h2 id="([^"]+)"[^>]*>(.*?)</h2>', re.S)
    for match in pattern.finditer(source):
        if match.group(1):
            chapters.append((str(len(chapters) + 1), strip_tags(match.group(2)), match.group(1), []))
        elif chapters:
            number, _, _, sections = chapters[-1]
            sections.append((f"{number}.{len(sections) + 1}", strip_tags(match.group(4)), match.group(3)))
    return chapters


def page_of(pages, anchor):
    return str(pages.get(anchor, "")) if pages else "00"


def contents(chapters, pages):
    def entry(css, number, title, anchor):
        return (
            f'<li class="{css}"><a class="entry" href="#{anchor}"><span class="num">{number}</span>'
            f'<span class="title">{html.escape(title)}</span><span class="dots"></span>'
            f'<span class="pg">{page_of(pages, anchor)}</span></a></li>'
        )

    lines = ["<ol>"]
    for number, title, anchor, sections in chapters:
        lines.append(entry("toc-chapter", number, title, anchor))
        lines += [entry("toc-section", n, t, a) for n, t, a in sections]
    lines.append(entry("toc-chapter", "", "Index", "index"))
    lines.append("</ol>")
    return "\n".join(lines)


def sort_key(text):
    return re.sub(r"[^a-z0-9 ]", "", text.lower()).strip()


def index(entries, pages):
    terms = defaultdict(lambda: defaultdict(list))
    names = {}
    for main, sub, anchor in entries:
        key = sort_key(main)
        names.setdefault(key, main)
        terms[key][sub].append(anchor)

    def links(anchors):
        seen, out = set(), []
        ordered = sorted(anchors, key=lambda a: pages.get(a, 0) if pages else 0)
        for anchor in ordered:
            label = page_of(pages, anchor)
            # Before the pages are known every anchor is linked, so the browser marks where each one is.
            if pages and label in seen:
                continue
            seen.add(label)
            out.append(f'<a class="page" href="#{anchor}">{label}</a>')
        return ", ".join(out)

    lines = ['<div class="columns">']
    letter = None
    for key in sorted(terms):
        first = key[:1].upper()
        group = "0–9" if first.isdigit() else first
        if group != letter:
            letter = group
            lines.append(f'<div class="letter">{group}</div>')
        subs = terms[key]
        name = html.escape(names[key])
        main_links = links(subs[""]) if "" in subs else ""
        lines.append(f'<div class="term">{name}{", " + main_links if main_links else ""}</div>')
        for sub in sorted((s for s in subs if s), key=sort_key):
            lines.append(f'<div class="sub">{html.escape(sub)}, {links(subs[sub])}</div>')
    lines.append("</div>")
    return "\n".join(lines)


def print_pdf(browser, page, pdf):
    # Edge's launcher can return before the browser it starts has written the PDF, so it's printed to a new name and
    # waited for until it's whole.
    printing = pdf.with_suffix(".printing.pdf")
    if printing.exists():
        printing.unlink()
    with tempfile.TemporaryDirectory() as profile:
        subprocess.run(
            [
                browser,
                "--headless",
                "--disable-gpu",
                "--no-first-run",
                f"--user-data-dir={profile}",
                "--no-pdf-header-footer",
                "--allow-file-access-from-files",
                f"--print-to-pdf={printing}",
                page.as_uri(),
            ],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=180,
        )
        deadline = time.monotonic() + 180
        while True:
            if printing.exists():
                try:
                    PdfReader(str(printing))
                    break
                except Exception:
                    pass
            if time.monotonic() > deadline:
                sys.exit("The browser didn't print the guide")
            time.sleep(0.5)
        # Let the browser let go of its profile before it's deleted.
        time.sleep(1)
    os.replace(printing, pdf)


def anchor_pages(pdf):
    reader = PdfReader(str(pdf))
    pages = {}
    for name, destination in reader.named_destinations.items():
        pages[name.lstrip("/")] = reader.get_destination_page_number(destination) + 1
    return pages, len(reader.pages)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--browser", help="Edge or Chrome to print with")
    parser.add_argument("--capture", action="store_true", help="take the pictures again from the app first")
    arguments = parser.parse_args()
    if arguments.capture:
        capture()

    browser = arguments.browser or next((b for b in BROWSERS if os.path.exists(b)), None) or shutil.which("msedge") or shutil.which("chrome")
    if not browser:
        sys.exit("Couldn't find Microsoft Edge or Google Chrome; give one with --browser")

    source = SOURCE.read_text(encoding="utf-8").replace("{{VERSION}}", html.escape(version()))
    source = size_pictures(source)
    source, entries = tag_index_entries(source)
    chapters = outline(source)

    pages = None
    for attempt in range(4):
        page = source.replace("{{CONTENTS}}", contents(chapters, pages)).replace("{{INDEX}}", index(entries, pages))
        BUILT_HTML.write_text(page, encoding="utf-8")
        print_pdf(browser, BUILT_HTML, BUILT_PDF)
        found, count = anchor_pages(BUILT_PDF)
        missing = sorted(({a for _, _, a in entries} | {c[2] for c in chapters}) - set(found))
        if missing:
            print(f"Not found in the PDF: {', '.join(missing)}", file=sys.stderr)
        if found == pages:
            print(f"Wrote {BUILT_PDF.relative_to(ROOT)}: {count} pages, {len(chapters)} chapters, {len(entries)} index entries")
            return
        pages = found
    sys.exit("The page numbers didn't settle")


if __name__ == "__main__":
    main()
