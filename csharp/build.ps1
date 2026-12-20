# Builds both versions:
#   .\FaceGallery-Local  runs through Microsoft's signed dotnet.exe (needs the .NET 9 Desktop Runtime)
#   .\FaceGallery        portable EXE for other computers; with -Thumbprint it is also signed:
#   .\build.ps1 -Thumbprint <thumbprint of a code-signing certificate in Cert:\CurrentUser\My>
param([string]$Thumbprint, [string]$TimestampServer = 'http://timestamp.digicert.com')
$ErrorActionPreference = 'Stop'
# Built in a short temporary path: the publish step cannot copy files beyond 260 characters.
$work = Join-Path $env:TEMP ('fg' + [Guid]::NewGuid().ToString('N').Substring(0, 6))
try {
    robocopy "$PSScriptRoot\app" $work /E /XD bin obj /NFL /NDL /NJH /NJS | Out-Null
    $common = '-c', 'Release', '-r', 'win-x64', '-p:PublishReadyToRun=true', '-p:DebugType=none', '--nologo', '-v', 'q'
    dotnet publish "$work\FaceGallery.csproj" @common --self-contained false -o "$work\out\local"
    if ($LASTEXITCODE) { throw 'Build failed (local)' }
    dotnet publish "$work\FaceGallery.csproj" @common --self-contained true -p:PublishSingleFile=true -o "$work\out\portable"
    if ($LASTEXITCODE) { throw 'Build failed (portable)' }
    Remove-Item "$work\out\local\FaceGallery.exe"
    robocopy "$work\out\local" "$PSScriptRoot\FaceGallery-Local\app" /MIR /NFL /NDL /NJH /NJS | Out-Null
    robocopy "$work\out\portable" "$PSScriptRoot\FaceGallery" /MIR /NFL /NDL /NJH /NJS | Out-Null
}
finally { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
[IO.File]::WriteAllText("$PSScriptRoot\FaceGallery-Local\FaceGallery.cmd", "@start `"`" /min dotnet `"%~dp0app\FaceGallery.dll`"`r`n")
if ($Thumbprint) {
    $sig = Set-AuthenticodeSignature "$PSScriptRoot\FaceGallery\FaceGallery.exe" (Get-Item "Cert:\CurrentUser\My\$Thumbprint") -HashAlgorithm SHA256 -TimestampServer $TimestampServer
    if ($sig.Status -ne 'Valid') { throw "Signing failed: $($sig.StatusMessage)" }
}
exit 0
