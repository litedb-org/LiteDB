#!/usr/bin/env python3
"""Write what the released LiteDB 5.0.21 answers to the mapper scenarios; run only when the scenarios change."""
import hashlib
import pathlib
import subprocess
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
FileScenarios5021.Write(args[1]);
"""

root = pathlib.Path(__file__).resolve().parent.parent
resources = root / "LiteDB.Tests/Resources"


def pack(name, entry_name, content):
    with zipfile.ZipFile(resources / name, "w", zipfile.ZIP_DEFLATED) as archive:
        # A fixed date, so that the same content gives the same archive. The data file has the time of the upload.
        entry = zipfile.ZipInfo(entry_name, (2026, 1, 1, 0, 0, 0))
        entry.compress_type = zipfile.ZIP_DEFLATED
        archive.writestr(entry, content)
    print(name, hashlib.sha256((resources / name).read_bytes()).hexdigest())


project = f"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>
<TargetFramework>net8.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup><ItemGroup>
<Compile Include="{root}/LiteDB.Tests/Database/Compatibility5021*Scenarios.cs" />
<PackageReference Include="LiteDB" Version="[{VERSION}]" /></ItemGroup></Project>"""

with tempfile.TemporaryDirectory() as name:
    directory = pathlib.Path(name)
    (directory / "Corpus.csproj").write_text(project)
    (directory / "Program.cs").write_text(PROGRAM)
    text = directory / "scenarios.txt"
    data = directory / "files.db"
    subprocess.run(["dotnet", "run", "--project", str(directory), "-c", "Release", "--", str(text), str(data)], check=True, timeout=600)
    pack("MapperScenarios_5_0_21.zip", "scenarios.txt", text.read_bytes())
    pack("FileStorage_5_0_21.zip", "files.db", data.read_bytes())

package = pathlib.Path.home() / f".nuget/packages/litedb/{VERSION}/litedb.{VERSION}.nupkg"
print("package", hashlib.sha256(package.read_bytes()).hexdigest() if package.exists() else "not in the default cache")
