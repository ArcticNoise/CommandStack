import argparse
import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def reports(paths):
    found = []
    for raw in paths:
        path = Path(raw)
        if path.is_dir():
            found.extend(sorted(path.rglob("coverage.cobertura.xml")))
        else:
            found.append(path)
    return found


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("paths", nargs="+")
    parser.add_argument("--min-line-rate", type=float)
    parser.add_argument("--min-branch-rate", type=float)
    args = parser.parse_args()
    files = reports(args.paths)
    if not files:
        print("no coverage reports found", file=sys.stderr)
        return 1

    failed = False
    for path in files:
        root = ET.parse(path).getroot()
        line_rate = float(root.attrib["line-rate"])
        branch_rate = float(root.attrib["branch-rate"])
        print(f"file {path}")
        print(f"line-rate {root.attrib.get('line-rate')}")
        print(f"branch-rate {root.attrib.get('branch-rate')}")
        print(f"lines-covered {root.attrib.get('lines-covered')}")
        print(f"lines-valid {root.attrib.get('lines-valid')}")
        print(f"branches-covered {root.attrib.get('branches-covered')}")
        print(f"branches-valid {root.attrib.get('branches-valid')}")
        for cls in root.findall(".//class"):
            filename = cls.attrib.get("filename", "")
            for line in cls.findall("lines/line"):
                hits = line.attrib.get("hits")
                cond = line.attrib.get("condition-coverage")
                if hits == "0" or (cond and not cond.startswith("100%")):
                    number = line.attrib.get("number")
                    print(f"gap {filename}:{number} hits={hits} {cond or ''}".rstrip())
        if args.min_line_rate is not None and line_rate < args.min_line_rate:
            print(f"line-rate {line_rate} is below {args.min_line_rate}", file=sys.stderr)
            failed = True
        if args.min_branch_rate is not None and branch_rate < args.min_branch_rate:
            print(f"branch-rate {branch_rate} is below {args.min_branch_rate}", file=sys.stderr)
            failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
