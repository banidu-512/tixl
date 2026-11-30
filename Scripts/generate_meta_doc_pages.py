"""Generates per-operator .meta/<Op>.md doc pages from the canonical sources:
the .t3ui descriptions and the .cs input/output declarations.

Style follows the DepthAnything package's .meta pages (# Title / ## Overview /
## Inputs / ## Outputs / ## Use Cases). Run from the repo root:

    python Scripts/generate_meta_doc_pages.py Operators/Physics Operators/Volume Operators/StreamDiffusion
"""
import json
import re
import sys
from pathlib import Path

GUID = r'[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}'

INPUT_RE = re.compile(
    r'\[Input\(Guid\s*=\s*"(?P<guid>' + GUID + r')"[^\]]*\)\]\s*'
    r'(?:public\s+|private\s+)?(?:readonly\s+)?(?P<slot>\w+)<(?P<type>[^>]+)>\s+'
    r'(?P<name>\w+)\s*=\s*new\((?P<default>[^;]*)\)\s*;', re.S)
OUTPUT_RE = re.compile(
    r'\[Output\(Guid\s*=\s*"(?P<guid>' + GUID + r')"[^\]]*\)\]\s*'
    r'(?:public\s+|private\s+)?(?:new\s+)?readonly\s+(?P<slot>\w+)<(?P<type>[^>]+)>\s+'
    r'(?P<name>\w+)\s*=', re.S)


def load_t3ui(t3ui_path):
    raw = t3ui_path.read_text(encoding='utf-8-sig')
    return json.loads(re.sub(r'/\*.*?\*/', '', raw, flags=re.S))


def clean_default(literal):
    text = literal.strip()
    return text if text else None


def format_default(default):
    if default is None:
        return ''
    text = clean_default(default)
    return f' (default: `{text}`)' if text else ''


def bullet(kind, name, type_name, description, default=''):
    line = f'- **{type_name} {name}**'
    if description:
        line += f' - {description}'
    line += default
    return line


def describe_inputs(cs_source, t3ui, lines):
    descriptions = {entry.get('InputId', '').lower(): entry.get('Description') or ''
                    for entry in t3ui.get('InputUis', [])}
    for match in INPUT_RE.finditer(cs_source):
        name = match.group('name')
        if name.startswith('_'):
            continue
        description = descriptions.get(match.group('guid').lower(), '')
        default = format_default(match.group('default'))
        lines.append(bullet('Input', name, match.group('type').strip(), description, default))


def describe_outputs(cs_source, t3ui, lines):
    descriptions = {entry.get('OutputId', '').lower(): entry.get('Description') or ''
                    for entry in t3ui.get('OutputUis', [])}
    for match in OUTPUT_RE.finditer(cs_source):
        description = descriptions.get(match.group('guid').lower(), '')
        lines.append(bullet('Output', match.group('name'), match.group('type').strip(), description))


def related_ops(description):
    return sorted(set(re.findall(r'\[(\w+)\]', description or '')))


def generate_page(op_name, cs_path, t3ui_path):
    t3ui = load_t3ui(t3ui_path)
    cs_source = cs_path.read_text(encoding='utf-8-sig')
    description = (t3ui.get('Description') or '').replace('\\n', '\n')
    lines = [f'# {op_name} Operator', '', '## Overview', description.strip(), '']

    input_lines = []
    describe_inputs(cs_source, t3ui, input_lines)
    if input_lines:
        lines += ['## Inputs'] + input_lines + ['']

    output_lines = []
    describe_outputs(cs_source, t3ui, output_lines)
    if output_lines:
        lines += ['## Outputs'] + output_lines + ['']

    related = [name for name in related_ops(description) if name != op_name]
    if related:
        lines += ['## Related', ', '.join(f'`{name}`' for name in related), '']

    return '\n'.join(lines).rstrip() + '\n'


def find_op_files(package_dir):
    """Yields (op_name, cs_path, t3ui_path) for every operator that is not an example."""
    for t3ui_path in sorted(package_dir.rglob('*.t3ui')):
        if any(part in {'bin', 'obj', '.temp'} for part in t3ui_path.parts):
            continue
        if 'Example' in t3ui_path.stem:
            continue
        cs_path = t3ui_path.with_suffix('.cs')
        t3_path = t3ui_path.with_suffix('.t3')
        if cs_path.exists() and t3_path.exists():
            yield t3ui_path.stem, cs_path, t3ui_path


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 1

    for package_arg in sys.argv[1:]:
        package_dir = Path(package_arg)
        meta_dir = package_dir / '.meta'
        meta_dir.mkdir(exist_ok=True)
        count = 0
        for op_name, cs_path, t3ui_path in find_op_files(package_dir):
            target = meta_dir / f'{op_name}.md'
            if target.exists():
                # Hand-written pages are canonical; the generator only fills gaps.
                continue
            page = generate_page(op_name, cs_path, t3ui_path)
            target.write_text(page, encoding='utf-8')
            count += 1
        print(f'{package_dir.name}: wrote {count} pages into {meta_dir}')


if __name__ == '__main__':
    sys.exit(main())
