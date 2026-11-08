import sys
import xml.etree.ElementTree as ET
from pathlib import Path

path = Path(sys.argv[1])
root = ET.parse(path).getroot()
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
        if line.attrib.get("hits") != "0":
            continue
        number = line.attrib.get("number")
        branch = line.attrib.get("condition-coverage", "")
        print(f"uncovered {filename}:{number} {branch}".rstrip())
