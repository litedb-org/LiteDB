#!/usr/bin/env python3
"""Write what the released LiteDB 5.0.21 answers to the mapper scenarios; run only when the scenarios change."""
import hashlib
import pathlib
import subprocess
import sys
import tempfile
import zipfile

VERSION = "5.0.21"
PROGRAM = """
using System.IO; using LiteDB.Tests.Database;
using var writer = new StreamWriter(args[0]) { NewLine = "\\n" };
foreach (var section in MapperScenarios5021.All()) {
    writer.WriteLine("## " + section.Key);
    foreach (var line in section.Value()) writer.WriteLine(line);
}
"""

root = pathlib.Path(__file__).resolve().parent.parent
output = root / "LiteDB.Tests/Resources/MapperScenarios_5_0_21.zip"
project = f"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>
<TargetFramework>net8.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup><ItemGroup>
<Compile Include="{root}/LiteDB.Tests/Database/Compatibility5021*Scenarios.cs" />
<PackageReference Include="LiteDB" Version="[{VERSION}]" /></ItemGroup></Project>"""

with tempfile.TemporaryDirectory() as name:
    directory = pathlib.Path(name)
    (directory / "Corpus.csproj").write_text(project)
    (directory / "Program.cs").write_text(PROGRAM)
    text = directory / "scenarios.txt"
    subprocess.run(["dotnet", "run", "--project", str(directory), "-c", "Release", "--", str(text)], check=True, timeout=600)
    with zipfile.ZipFile(output, "w", zipfile.ZIP_DEFLATED) as archive:
        # A fixed date, so that the same scenarios give the same archive.
        entry = zipfile.ZipInfo("scenarios.txt", (2026, 1, 1, 0, 0, 0))
        entry.compress_type = zipfile.ZIP_DEFLATED
        archive.writestr(entry, text.read_bytes())

package = pathlib.Path.home() / f".nuget/packages/litedb/{VERSION}/litedb.{VERSION}.nupkg"
print("package", hashlib.sha256(package.read_bytes()).hexdigest() if package.exists() else "not in the default cache")
print("archive", hashlib.sha256(output.read_bytes()).hexdigest(), file=sys.stdout)
