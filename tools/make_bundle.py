"""
Assembles the Autodesk App Store bundle from the Release builds.

    python tools/make_bundle.py [--icons <folder with icon32.png>]

Build first, for every Revit year, without deploying:
    dotnet build Source/MCP.sln -c Release.R25 -p:Platform=x64 -p:DeployToRevit=false

Output: dist/HadyMCPforRevit.bundle and dist/HadyMCPforRevit.bundle.zip

    HadyMCPforRevit.bundle/
        PackageContents.xml
        Contents/
            2022/ ... 2026/     MCP.addin + MCP/ (MCP.dll and what it needs)
            Resources/          icon32.png, help.html
"""
import argparse, os, shutil, sys, zipfile
import xml.etree.ElementTree as ET
from xml.sax.saxutils import quoteattr

NAME = 'MCP for Revit'
BUNDLE = 'HadyMCPforRevit.bundle'
VERSION = '1.0.0'
COMPANY = 'Hady'
DESCRIPTION = ('Lets an AI assistant such as Claude work in the open Revit model through a local '
               'Model Context Protocol (MCP) server: read the model, create and edit elements, '
               'sheets and views, and export, with every change one Undo step.')
# Fixed for the life of the product: the installer uses UpgradeCode to replace an older version.
UPGRADE_CODE = '{0F4574FE-0596-4D71-B99E-4DCA7A2261B6}'
# New for every released version.
PRODUCT_CODE = '{AF48EF10-B643-4E36-BB4F-B513EC7EE5E4}'
YEARS = ['2022', '2023', '2024', '2025', '2026']
SKIP_EXT = {'.pdb'}
SKIP_NAMES = {'MCP.xml'}

ADDIN = '''<?xml version="1.0" encoding="utf-8" standalone="no"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>MCP for Revit</Name>
    <Assembly>.\\MCP\\MCP.dll</Assembly>
    <AddInId>a67af9ef-3428-4011-8b03-e3181a27e62f</AddInId>
    <FullClassName>MCP.App</FullClassName>
    <VendorId>HADY</VendorId>
    <VendorDescription>Hady - MCP for Revit</VendorDescription>
  </AddIn>
</RevitAddIns>
'''


def package_contents():
    q = quoteattr
    lines = [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<ApplicationPackage SchemaVersion="1.0"',
        '                    AutodeskProduct="Revit"',
        '                    ProductType="Application"',
        f'                    Name={q(NAME)}',
        f'                    AppVersion={q(VERSION)}',
        f'                    Description={q(DESCRIPTION)}',
        f'                    Author={q(COMPANY)}',
        '                    Icon="./Contents/Resources/icon32.png"',
        '                    OnlineDocumentation=""',
        '                    HelpFile="./Contents/Resources/help.html"',
        f'                    ProductCode={q(PRODUCT_CODE)}',
        f'                    UpgradeCode={q(UPGRADE_CODE)}',
        f'                    FriendlyVersion={q(VERSION)}',
        '                    SupportedLocales="Enu"',
        '                    AppNameSpace="appstore.exchange.autodesk.com">',
        # Url, Email and Phone are the publisher's own: fill them in before submitting.
        f'  <CompanyDetails Name={q(COMPANY)} Url="" Email="" Phone=" " />',
        f'  <RuntimeRequirements OS="Win64" Platform="Revit" SeriesMin="R{YEARS[0]}" SeriesMax="R{YEARS[-1]}" />',
    ]
    for y in YEARS:
        lines += [
            f'  <Components Description="{y} parts">',
            f'    <RuntimeRequirements OS="Win64" Platform="Revit" SeriesMin="R{y}" SeriesMax="R{y}" />',
            f'    <ComponentEntry AppName={q(NAME)} Version={q(VERSION)} ModuleName="./Contents/{y}/MCP.addin" AppDescription={q(NAME)} />',
            '  </Components>',
        ]
    lines.append('</ApplicationPackage>')
    return '\r\n'.join(lines) + '\r\n'


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--icons', default=None, help='folder holding icon32.png (default: tools/store)')
    args = ap.parse_args()

    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    icons = args.icons or os.path.join(root, 'tools', 'store')
    dist = os.path.join(root, 'dist')
    bundle = os.path.join(dist, BUNDLE)
    if os.path.isdir(bundle):
        shutil.rmtree(bundle)
    contents = os.path.join(bundle, 'Contents')
    os.makedirs(os.path.join(contents, 'Resources'))

    for y in YEARS:
        src = os.path.join(root, 'Source', 'bin', 'Release.R' + y[2:])
        if not os.path.isfile(os.path.join(src, 'MCP.dll')):
            sys.exit(f'Release.R{y[2:]} is not built: {src}')
        dst = os.path.join(contents, y, 'MCP')
        shutil.copytree(src, dst, ignore=lambda d, names: [
            n for n in names if os.path.splitext(n)[1].lower() in SKIP_EXT or n in SKIP_NAMES])
        with open(os.path.join(contents, y, 'MCP.addin'), 'w', encoding='utf-8', newline='') as f:
            f.write(ADDIN.replace('\n', '\r\n'))

    shutil.copyfile(os.path.join(icons, 'icon32.png'), os.path.join(contents, 'Resources', 'icon32.png'))
    shutil.copyfile(os.path.join(root, 'Source', 'Resources', 'help.html'), os.path.join(contents, 'Resources', 'help.html'))

    xml = package_contents()
    ET.fromstring(xml.encode('utf-8'))  # must parse
    with open(os.path.join(bundle, 'PackageContents.xml'), 'w', encoding='utf-8', newline='') as f:
        f.write(xml)

    zip_path = os.path.join(dist, BUNDLE + '.zip')
    if os.path.exists(zip_path):
        os.remove(zip_path)
    count = size = 0
    with zipfile.ZipFile(zip_path, 'w', zipfile.ZIP_DEFLATED) as z:
        for folder, _, files in os.walk(bundle):
            for name in files:
                full = os.path.join(folder, name)
                z.write(full, os.path.relpath(full, dist))
                count += 1
                size += os.path.getsize(full)
    print(f'{bundle}\n  {count} files, {size / 1048576:.1f} MB')
    print(f'{zip_path}\n  {os.path.getsize(zip_path) / 1048576:.1f} MB')


if __name__ == '__main__':
    main()
