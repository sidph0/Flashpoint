# Use a versioned location so an earlier compiler cannot silently omit FNA methods.
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot 'Client\Compiler\8.0.23'
$tool = Join-Path $folder 'tools\crossgen2.exe'
if (!(Test-Path -LiteralPath $tool)) {
    $zip = Join-Path $PSScriptRoot "Client\crossgen2-$([guid]::NewGuid()).zip"
    try {
        Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.crossgen2.win-x64/8.0.23/microsoft.netcore.app.crossgen2.win-x64.8.0.23.nupkg' -OutFile $zip
        if ((Get-FileHash $zip).Hash -ne '32DB4102D31879A6D41B7207A4721E5DF4FE7BDAD048E670C04B56B0CC8A98CE') { throw 'Unexpected compiler package' }
        Expand-Archive $zip $folder -Force
    } finally { if (Test-Path $zip) { Remove-Item $zip } }
}
if ((Get-FileHash $tool).Hash -ne '35774C0BAE559799B471853B404D1EAE560C8E17D6579A8A406FC1814D461407') { throw 'Unexpected compiler executable' }
$tool
