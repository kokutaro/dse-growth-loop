"""Generate a dummy workbook whose sheets, source spans and profile rows each span two pages."""
from pathlib import Path
from zipfile import ZipFile, ZipInfo

root = Path(__file__).parent
s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
p = "http://schemas.openxmlformats.org/package/2006/relationships"
sheets = range(1, 102)
names = "".join(f'<sheet name="架空職歴{i:03}" sheetId="{i}" r:id="s{i}"/>' for i in sheets)
rels = "".join(f'<Relationship Id="s{i}" Type="{r}/worksheet" Target="worksheets/sheet{i}.xml"/>' for i in sheets)

with ZipFile(root / "profile.xlsx") as template, ZipFile(root / "many-sheets.xlsx", "w") as result:
    for path in ("[Content_Types].xml", "_rels/.rels"):
        result.writestr(ZipInfo(path), template.read(path))
    result.writestr(ZipInfo("xl/workbook.xml"), f'<workbook xmlns="{s}" xmlns:r="{r}"><sheets>{names}</sheets></workbook>')
    result.writestr(ZipInfo("xl/_rels/workbook.xml.rels"), f'<Relationships xmlns="{p}">{rels}</Relationships>')
    for i in sheets:
        result.writestr(ZipInfo(f"xl/worksheets/sheet{i}.xml"),
                        f'<worksheet xmlns="{s}"><sheetData><row r="1"><c r="A1" t="inlineStr">'
                        f'<is><t>架空の業務記録{i:03}</t></is></c></row></sheetData></worksheet>')
