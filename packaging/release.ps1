# Makes the files of a PX86 release, in the folder Downloads:
#
#   PX86-1.0a-win-x64.zip                    PX86 with .NET: unzip and play
#   PX86-1.0a-win-x64-without-dotnet.zip     the same for PCs that have .NET 10 and ASP.NET Core 10
#   PX86-1.0a-setup.exe                      the installer, where the consoles can be chosen
#   SHA256SUMS.txt                            the checksums of these
#   release-page.md                           the text for the release page on GitHub
#
#   packaging\release.ps1                       the BIOS files come from ..\PX86-PS2Bios and ..\PX86-XBoxBios
#   packaging\release.ps1 -Bios folder          a folder with px86_ps2bios.bin, px86_xboxbios.bin and px86_xboxmcpx.bin
#   packaging\release.ps1 -Tag v1.0a           for the real release: the version and the BIOS files must be those in Directory.Build.props
#
# The same script runs on a developer's PC and on GitHub. It needs the .NET 10 SDK and Visual Studio
# (Visual C++ runtime files). It builds in the temporary
# folder and touches neither the bin nor the obj folders of the projects.
param([string]$Bios = '', [string]$Tag = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'Downloads'; $work = Join-Path ([IO.Path]::GetTempPath()) 'PX86-release'
$build = Join-Path $work 'build'; $stage = Join-Path $work 'stage'; $app = Join-Path $stage 'PX86\app'

$properties = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup; $version = $properties.ReleaseVersion
if ($Tag -and $Tag -ne "v$version") { throw "The tag is $Tag, but Directory.Build.props has the version $version" }
"PX86 $version"

# What comes from outside the repository; all of it is looked for before the build starts
$roms = foreach ($rom in @(
        @{ File = 'px86_ps2bios.bin'; From = 'PX86-PS2Bios'; Console = 'Playstation 2'; Size = 4MB; Version = $properties.PS2BiosVersion; Hash = $properties.PS2BiosHash },
        @{ File = 'px86_xboxbios.bin'; From = 'PX86-XBoxBios'; Console = 'Xbox'; Size = 1MB; Version = $properties.XboxBiosVersion; Hash = $properties.XboxBiosHash },
        @{ File = 'px86_xboxmcpx.bin'; From = 'PX86-XBoxBios'; Console = 'Xbox'; Size = 512; Version = $properties.XboxBiosVersion; Hash = $properties.XboxMcpxHash })) {
    $rom.Path = if ($Bios) { Join-Path $Bios $rom.File } else { Join-Path $root "..\$($rom.From)\build\release\$($rom.File)" }
    if (!(Test-Path $rom.Path)) { throw "$($rom.Path) was not found. Build $($rom.From) next to this repository, or give a folder with the ROMs with -Bios" }
    if ((Get-Item $rom.Path).Length -ne $rom.Size) { throw "$($rom.Path) does not have $($rom.Size) bytes" }
    $rom.Found = (Get-FileHash $rom.Path).Hash.ToLower()
    if ($rom.Found -ne $rom.Hash) {
        $text = "$($rom.Path) is not the one of $($rom.From) $($rom.Version) that Directory.Build.props names"
        if ($Tag) { throw $text }
        Write-Warning $text       # for tests on this PC
    }
    $rom
}

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$crt = if (Test-Path $vswhere) {
    & $vswhere -all -prerelease -products * -property installationPath | ForEach-Object { Get-Item "$_\VC\Redist\MSVC\*\x64\Microsoft.VC*.CRT" -ErrorAction SilentlyContinue } |
        Sort-Object { [version]$_.Parent.Parent.Name } | Select-Object -Last 1
}
if (!$crt) { throw 'The Visual C++ runtime files were not found. Install the C++ tools of Visual Studio' }

$runtimes = & dotnet --list-runtimes | ForEach-Object { if ($_ -match '^(\S+) (10\.\d+\.\d+) \[(.+)\]$') { [pscustomobject]@{ Name = $Matches[1]; Version = $Matches[2]; Folder = $Matches[3] } } }
$dotnet = $runtimes | Where-Object { $_.Name -eq 'Microsoft.NETCore.App' } | Sort-Object { [version]$_.Version } -Descending |
    Where-Object { $v = $_.Version; $runtimes | Where-Object { $_.Name -eq 'Microsoft.AspNetCore.App' -and $_.Version -eq $v } } | Select-Object -First 1
if (!$dotnet) { throw 'The .NET 10 and ASP.NET Core 10 runtimes were not found' }
$dotnetRoot = Split-Path (Split-Path $dotnet.Folder)
$roms | ForEach-Object { "BIOS          $((Resolve-Path $_.Path).Path)" }
"Visual C++    $($crt.Parent.Parent.Name)"
".NET          $($dotnet.Version)"

# Always from the start: nothing of an earlier build gets into a release
foreach ($folder in $work, $out) {
    if (Test-Path $folder) { Remove-Item -Recurse -Force $folder }
    New-Item -ItemType Directory $folder | Out-Null
}

# The program. One PX86.exe starts with the .NET that is installed, the other with the one in app\dotnet
# (that path counts from PX86.dll).
$shared = Join-Path $build 'with-dotnet'
Push-Location $root
# The compiler writes the paths of the sources into the files. These names go there instead of the folders of this PC.
$oldMap = $env:PathMap; $env:PathMap = "$root=/PX86,$work=/build"
try {
    & dotnet build PX86.slnx -c Release --artifacts-path $build -v q -nologo -clp:ErrorsOnly
    if ($LASTEXITCODE) { throw 'PX86 did not build' }
    foreach ($kind in @($app), @($shared, '-p:AppHostRelativeDotNet=dotnet')) {
        & dotnet publish PX86\PX86.csproj -c Release -r win-x64 --self-contained false --artifacts-path $build -v q -nologo -clp:ErrorsOnly -p:DebugType=none -o @kind
        if ($LASTEXITCODE) { throw 'PX86 was not published' }
    }
}
finally { $env:PathMap = $oldMap; Pop-Location }
$consoles = Get-ChildItem $root -Directory -Filter 'PX86.*Emulator' | ForEach-Object Name
foreach ($console in $consoles) { Copy-Item "$build\bin\$console\release\$console.dll" $app }
foreach ($file in Get-ChildItem "$app\PX86*.dll") {
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($file.FullName)).Replace("`0", '')
    if ($text.IndexOf($env:USERPROFILE, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "$($file.Name) has a path of this PC in it" }
}
Copy-Item "$PSScriptRoot\shaderc\shaderc_shared.dll" $app
foreach ($file in 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll') { Copy-Item "$($crt.FullName)\$file" $app }

# PX86.exe goes to the top folder. It has the path of its program in it, with room for 1024 bytes.
function Place([string]$From) {
    $exe = [IO.File]::ReadAllBytes($From); $latin = [Text.Encoding]::GetEncoding(28591)
    $text = $latin.GetString($exe); $at = $text.IndexOf("PX86.dll`0", [StringComparison]::Ordinal)
    if ($at -lt 0 -or $text.IndexOf("PX86.dll`0", $at + 1, [StringComparison]::Ordinal) -ge 0) { throw 'The program path in PX86.exe was not found' }
    $path = $latin.GetBytes('app\PX86.dll')
    for ($i = 8; $i -le $path.Length; $i++) { if ($exe[$at + $i]) { throw 'There is no room for the program path in PX86.exe' } }
    [Array]::Copy($path, 0, $exe, $at, $path.Length)
    [IO.File]::WriteAllBytes("$stage\PX86\PX86.exe", $exe)
}
Place "$app\PX86.exe"
Remove-Item "$app\PX86.exe", "$app\LICENSE.txt"      # the license is libwebp's, which the notices have too

# The BIOS files, where the settings expect them
foreach ($rom in $roms) {
    $folder = Join-Path $stage "PX86\Devices\Consoles\$($rom.Console)\BIOS"
    New-Item -ItemType Directory -Force $folder | Out-Null
    Copy-Item $rom.Path $folder
}

# Texts
function Fill([string]$From, [string]$To) {
    $filled = [IO.File]::ReadAllText($From).Replace('{version}', $version).Replace('{dotnet}', $dotnet.Version)
    $filled = $filled.Replace('{biosversion}', $properties.PS2BiosVersion).Replace('{bios}', $roms[0].Found)
    $filled = $filled.Replace('{xboxbiosversion}', $properties.XboxBiosVersion).Replace('{xboxbios}', $roms[1].Found).Replace('{xboxmcpx}', $roms[2].Found)
    if ($To -like '*.txt') { $filled = $filled.Replace("`r`n", "`n").Replace("`n", "`r`n") }
    [IO.File]::WriteAllText($To, $filled)
}
Fill "$PSScriptRoot\README.txt" "$stage\PX86\README.txt"
Fill "$PSScriptRoot\PatchNotes.txt" "$stage\PX86\PatchNotes.txt"
Copy-Item "$root\LICENSE" "$stage\PX86\LICENSE.txt"
Fill "$PSScriptRoot\THIRD-PARTY-NOTICES.txt" "$app\THIRD-PARTY-NOTICES.txt"
Fill "$PSScriptRoot\release-page.txt" "$out\release-page.md"

# The ZIP files: first without .NET, then with it
$tar = "$env:SystemRoot\System32\tar.exe"
function Pack([string]$Name) {
    & $tar -a -c -f "$out\$Name" -C $stage PX86
    if ($LASTEXITCODE) { throw "$Name was not written" }
}
Pack "PX86-$version-win-x64-without-dotnet.zip"
foreach ($part in "host\fxr\$($dotnet.Version)", "shared\Microsoft.NETCore.App\$($dotnet.Version)", "shared\Microsoft.AspNetCore.App\$($dotnet.Version)") {
    New-Item -ItemType Directory -Force (Split-Path "$app\dotnet\$part") | Out-Null
    Copy-Item -Recurse "$dotnetRoot\$part" "$app\dotnet\$part"
}
Copy-Item "$dotnetRoot\LICENSE.txt", "$dotnetRoot\ThirdPartyNotices.txt" "$app\dotnet"
Place "$shared\PX86.exe"
Pack "PX86-$version-win-x64.zip"

# The installer: our own, made with the C# compiler of Windows. It has the ZIP with .NET in it.
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$setup = Join-Path $build 'setup'; New-Item -ItemType Directory -Force $setup | Out-Null
Set-Content -Encoding ascii "$setup\Version.cs" "[assembly: System.Reflection.AssemblyVersion(`"$($properties.Version).0`")] [assembly: System.Reflection.AssemblyInformationalVersion(`"$version`")]"
function Compile([string]$To, [string[]]$Resources) {
    & $csc /nologo /target:winexe /platform:anycpu /optimize+ "/out:$To" "/win32icon:$root\PX86\Resources\PX86_Icon.ico" "/win32manifest:$PSScriptRoot\Setup.manifest" `
        /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Microsoft.CSharp.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
        @($Resources | ForEach-Object { "/resource:$_" }) "$PSScriptRoot\Setup.cs" "$setup\Version.cs"
    if ($LASTEXITCODE) { throw "$To did not compile" }
}
$logo = "$root\PX86\Resources\PlainLogo3.png,Logo.png"
Compile "$setup\Uninstall.exe" @($logo)
$pictures = @{ ps1 = '00'; ps2 = '01'; xbox = '02'; gc = '03'; gb = '04'; gba = '05'; snes = '06'; nes = '07'; genesis = '08'; dreamcast = '09'; gbc = '11'; nds = '12'; saturn = '13'; n64 = 'N64-System' }
$icons = $pictures.GetEnumerator() | ForEach-Object { "$root\PX86\Resources\Consoles\Console-$($_.Value).png,$($_.Key).png" }
Compile "$out\PX86-$version-setup.exe" @(@($logo) + $icons + "$out\PX86-$version-win-x64.zip,PX86.zip" + "$setup\Uninstall.exe,Uninstall.exe")

$files = Get-ChildItem $out -File | Where-Object { $_.Extension -in '.zip', '.exe' }
[IO.File]::WriteAllText("$out\SHA256SUMS.txt", (($files | ForEach-Object { "$((Get-FileHash $_.FullName).Hash.ToLower())  $($_.Name)`n" }) -join ''))
''
$files | ForEach-Object { '{0,-45} {1,6:N1} MB' -f $_.Name, ($_.Length / 1MB) }
Remove-Item -Recurse -Force $work
