"""Writes Strings.g.cs, the typed access to NyxRepair's text, from Strings.resx.

    python tools/localization/generate_strings.py

Run it after any change to Strings.resx, and after adding a translation file
(Strings.<culture>.resx). Translating needs no run otherwise. A test fails when the generated
class and the .resx files disagree.

Keys are dotted, like Checks.Disk.Title, and become nested classes: Strings.Checks.Disk.Title.
A string without arguments becomes a property. One with
ICU MessageFormat arguments, like "{count, plural, one {# file} other {# files}} in {folder}",
becomes a method with one parameter per argument, in the order they first appear: plural
counts as long, everything else as object.
"""

import pathlib
import re
import sys
import xml.etree.ElementTree as ElementTree
from xml.sax.saxutils import escape

ROOT = pathlib.Path(__file__).resolve().parents[2]
FOLDER = ROOT / "src" / "NyxRepair.Core" / "Localization"
SOURCE = FOLDER / "Strings.resx"
TARGET = FOLDER / "Strings.g.cs"

CSHARP_KEYWORDS = {
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
    "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
    "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
    "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
    "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
    "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
    "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
    "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
}

IDENTIFIER = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")


class PatternError(ValueError):
    pass


def read_resx(path):
    """The data entries of a .resx file, in file order: (name, value, comment)."""
    tree = ElementTree.parse(path)
    entries = []
    for data in tree.getroot().findall("data"):
        # Only strings: a .resx can also hold files and images, which this tool doesn't use.
        if data.get("type") or data.get("mimetype"):
            continue
        value = data.find("value")
        comment = data.find("comment")
        text = (value.text or "") if value is not None else ""
        entries.append((data.get("name"), text, comment.text if comment is not None else None))
    return entries


def _skip_quoted(text, i, special):
    """At a quote: returns where parsing continues, following MessageFormat.NET's rules."""
    if i + 1 < len(text) and text[i + 1] == "'":
        return i + 2
    if i + 1 < len(text) and text[i + 1] in special:
        j = i + 1
        while j < len(text):
            if text[j] == "'":
                if j + 1 < len(text) and text[j + 1] == "'":
                    j += 2
                    continue
                return j + 1
            j += 1
        raise PatternError("a quote opened before a brace is never closed")
    # A lone apostrophe, as in "isn't", is just text.
    return i + 1


def _matching_brace(text, start, special):
    depth = 0
    i = start
    while i < len(text):
        c = text[i]
        if c == "'":
            i = _skip_quoted(text, i, special)
            continue
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                return i
        i += 1
    raise PatternError("a { is never closed")


def _split_top(body, limit):
    """Splits on commas outside nested braces, at most limit times."""
    parts, depth, current = [], 0, []
    for c in body:
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
        if c == "," and depth == 0 and len(parts) < limit:
            parts.append("".join(current))
            current = []
            continue
        current.append(c)
    parts.append("".join(current))
    return parts


def parse_arguments(pattern):
    """The arguments of an ICU MessageFormat pattern, in order of first use: [(name, kind)]."""
    found = {}

    def add(name, kind):
        if not IDENTIFIER.match(name):
            raise PatternError(f"argument name {name!r} isn't a plain identifier")
        # Used as a count anywhere means the parameter must be a number.
        if name not in found or kind == "plural":
            found[name] = kind

    def walk(text, in_plural):
        special = "{}#" if in_plural else "{}"
        i = 0
        while i < len(text):
            c = text[i]
            if c == "'":
                i = _skip_quoted(text, i, special)
                continue
            if c == "}":
                raise PatternError("a } has no {")
            if c == "{":
                end = _matching_brace(text, i, special)
                argument(text[i + 1:end])
                i = end + 1
                continue
            i += 1

    def argument(body):
        parts = _split_top(body, 2)
        name = parts[0].strip()
        if len(parts) == 1:
            add(name, "text")
            return
        kind = parts[1].strip()
        if kind in ("plural", "selectordinal", "select"):
            add(name, "plural" if kind != "select" else "text")
            cases = parts[2] if len(parts) > 2 else ""
            i = 0
            while i < len(cases):
                if cases[i] == "{":
                    end = _matching_brace(cases, i, "{}#")
                    walk(cases[i + 1:end], kind != "select")
                    i = end + 1
                    continue
                i += 1
        elif kind in ("number", "date", "time"):
            add(name, "text")
        else:
            raise PatternError(f"unknown argument type {kind!r}")

    walk(pattern, False)
    return list(found.items())


def identifier(name):
    return "@" + name if name in CSHARP_KEYWORDS else name


def build_tree(entries):
    tree = {}
    for name, value, comment in entries:
        parts = name.split(".")
        if not all(IDENTIFIER.match(p) for p in parts):
            raise PatternError(f"key {name!r}: every part must be a plain identifier")
        node = tree
        for part in parts[:-1]:
            child = node.setdefault(part, {})
            if not isinstance(child, dict):
                raise PatternError(f"key {name!r}: {part} is already a string")
            node = child
        if parts[-1] in node:
            raise PatternError(f"key {name!r} is used twice, or is also a group")
        node[parts[-1]] = (name, value, comment)
    return tree


def emit(tree, indent, lines, enclosing):
    for member, item in tree.items():
        if member in enclosing[-1:]:
            raise PatternError(f"{member} can't be named like the group it is in")
        if isinstance(item, dict):
            lines.append(f"{indent}public static class {member}")
            lines.append(f"{indent}{{")
            emit(item, indent + "    ", lines, enclosing + [member])
            lines.append(f"{indent}}}")
            lines.append("")
            continue

        key, value, comment = item
        summary = escape(value.replace("\r", "").replace("\n", " "))
        lines.append(f"{indent}/// <summary>{summary}</summary>")
        arguments = parse_arguments(value)
        if not arguments:
            lines.append(f'{indent}public static string {member} => Localizer.Get("{key}");')
        else:
            parameters = ", ".join(f"{'long' if kind == 'plural' else 'object?'} {identifier(n)}" for n, kind in arguments)
            values = ", ".join(f'("{n}", {identifier(n)})' for n, _ in arguments)
            lines.append(f'{indent}public static string {member}({parameters}) => Localizer.Format("{key}", {values});')
        lines.append("")
    if lines and lines[-1] == "":
        lines.pop()


def translations():
    cultures = []
    for path in sorted(FOLDER.glob("Strings.*.resx")):
        culture = path.name[len("Strings."):-len(".resx")]
        cultures.append(culture)
    return cultures


def generate():
    entries = read_resx(SOURCE)
    tree = build_tree(entries)
    lines = [
        "// <auto-generated>",
        "// Written by tools/localization/generate_strings.py from Strings.resx. Change the .resx and",
        "// run the script again rather than editing this file.",
        "// </auto-generated>",
        "#nullable enable",
        "",
        "namespace NyxRepair.Core.Localization;",
        "",
        "public static partial class Strings",
        "{",
        "    /// <summary>The cultures there is a Strings.&lt;culture&gt;.resx translation for.</summary>",
        "    public static IReadOnlyList<string> Translations { get; } = [" + ", ".join(f'"{c}"' for c in translations()) + "];",
        "",
    ]
    if "Translations" in tree:
        raise PatternError("Translations is reserved for the list of translations")
    emit(tree, "    ", lines, ["Strings"])
    lines.append("}")
    return "\n".join(lines) + "\n"


def main():
    try:
        code = generate()
    except PatternError as error:
        print(f"Strings.resx: {error}", file=sys.stderr)
        return 1
    TARGET.write_text(code, encoding="utf-8", newline="\n")
    print(f"wrote {TARGET.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
