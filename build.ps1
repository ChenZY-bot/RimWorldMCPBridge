param([Parameter(Mandatory)][string]$RimWorld)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $RimWorld 'RimWorldWin64_Data/Managed'
$sdk = (dotnet --list-sdks | Select-Object -Last 1)
if ($sdk -notmatch '^([^ ]+) \[(.+)\]') { throw 'Install a .NET SDK' }
$csc = Join-Path $Matches[2] "$($Matches[1])/Roslyn/bincore/csc.dll"
$refs = foreach ($name in 'mscorlib','System','System.Core','System.Xml','System.Runtime.Serialization','System.Numerics','netstandard','Assembly-CSharp','UnityEngine','UnityEngine.CoreModule','UnityEngine.IMGUIModule','UnityEngine.TextRenderingModule') {
    '/r:' + (Join-Path $managed "$name.dll")
}
$src = (Get-ChildItem "$PSScriptRoot/src/*.cs").FullName
New-Item -Force -ItemType Directory "$PSScriptRoot/Assemblies" | Out-Null
& dotnet $csc /nologo /noconfig /nostdlib+ /target:library /deterministic+ "/pathmap:$PSScriptRoot=/src" "/out:$PSScriptRoot/Assemblies/RimWorldMCPBridge.dll" @refs @src
exit $LASTEXITCODE
