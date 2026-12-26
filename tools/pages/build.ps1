#requires -Version 7.5
[CmdletBinding()]
param([string]$Destination = "$PSScriptRoot/../../artifacts/pages")
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$repo = 'https://github.com/VanDmitry/Specula-public'
$out = [IO.Path]::GetFullPath($Destination,$PWD.Path)
if ((Test-Path -LiteralPath $out) -and (Get-ChildItem -LiteralPath $out -Force)) {
    throw 'Select an empty destination with -Destination. Existing files are never deleted.'
}
$pages = [ordered]@{
    'index' = 'Project overview'
    'quick-start' = 'Quick start'
    'user-guide' = 'Using Precision'
    'measurements' = 'Measurements'
    'architecture' = 'Architecture'
    'deployment' = 'Deployment'
    'configuration' = 'Configuration'
    'operations' = 'Operator guide'
    'protocols' = 'Data and protocols'
    'build' = 'Build and run'
    'developer' = 'Developer guide'
    'contributing' = 'Contributing'
    'troubleshooting' = 'Troubleshooting'
    'status' = 'Status and limitations'
    'dependencies' = 'Dependencies'
}
$files = @{}
foreach ($key in $pages.Keys) {
    $sourcePath = switch ($key) {
        'contributing' { 'CONTRIBUTING.md' }
        'dependencies' { 'docs/DEPENDENCIES.md' }
        default { "docs/en/$key.md" }
    }
    $files[$sourcePath] = "$key.html"
}
[void][IO.Directory]::CreateDirectory("$out/guide")
[void][IO.Directory]::CreateDirectory("$out/assets")
foreach ($asset in 'index.html','style.css','field-guide.html','visual-guide.css','assets/precision-screen.png','assets/history-screen.png') {
    Copy-Item -LiteralPath "$root/site/$asset" -Destination "$out/$asset"
}
[void][IO.Directory]::CreateDirectory("$out/assets/visual-guide")
Copy-Item -Path "$root/site/assets/visual-guide/*.svg" -Destination "$out/assets/visual-guide"
Copy-Item -LiteralPath "$PSScriptRoot/guide.css" -Destination "$out/guide"
[void][IO.Directory]::CreateDirectory("$out/setup")
Copy-Item -LiteralPath "$root/setup/Resources.sha256" -Destination "$out/setup"
Copy-Item -LiteralPath "$root/ASSETS-LICENSE.md","$root/LICENSE" -Destination $out
[IO.File]::WriteAllText("$out/.nojekyll",'')
foreach ($path in $files.Keys) {
    $source = "$root/$path"
    $name = $files[$path]
    $title = $pages[[IO.Path]::GetFileNameWithoutExtension($name)]
    $links = foreach ($key in $pages.Keys) {
        $current = if ("$key.html" -eq $name) { ' aria-current="page"' } else { '' }
        '<a href="{0}.html"{1}>{2}</a>' -f $key,$current,$pages[$key]
    }
    $html = (ConvertFrom-Markdown -LiteralPath $source).Html
    $html = [regex]::Replace($html,'href="([^"]+)"',{
        param($match)
        $href = $match.Groups[1].Value
        if ($href -match '^(https://|#)') { return $match.Value }
        $relative,$hash = $href -split '#',2
        $target = [IO.Path]::GetFullPath($relative,(Split-Path $source))
        $item = [IO.Path]::GetRelativePath($root,$target).Replace('\','/')
        if ($item.StartsWith('..') -or !(Test-Path -LiteralPath $target)) { throw "Broken link in $path to $href" }
        $url = if ($files.ContainsKey($item)) { $files[$item] } else { "$repo/blob/v0.1.42/$item" }
        if ($hash) { $url += "#$hash" }
        return 'href="' + $url + '"'
    })
    $html = $html.Replace('<pre>','<pre tabindex="0">').Replace('<table>','<div class="table" tabindex="0"><table>').Replace('</table>','</table></div>')
    @"
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>$title · SPECULA 0.1.42</title>
<link rel="stylesheet" href="guide.css">
</head>
<body>
<a class="skip" href="#content">Skip to content</a>
<header><a class="brand" href="../index.html">SPECULA</a><a href="index.html">Docs</a><a href="$repo/releases/tag/v0.1.42">v0.1.42 ↗</a></header>
<div class="layout">
<aside><nav aria-label="All guides">$($links -join [Environment]::NewLine)</nav></aside>
<main id="content">
<p class="kicker">SPECULA &nbsp; / &nbsp; $title</p>
$html
<footer><a href="../index.html">SPECULA home</a><a href="$repo/issues">Issues</a><a href="$repo/blob/v0.1.42/LICENSE">AGPL-3.0-only</a><a href="$repo/blob/v0.1.42/ASSETS-LICENSE.md">Assets and marks</a></footer>
</main>
</div>
</body></html>
"@ | Set-Content -LiteralPath "$out/guide/$name" -Encoding utf8
}
# Resolve paths with exact case, including on Windows, before deploying to Pages.
$paths = @(Get-ChildItem -LiteralPath $out -File -Recurse | ForEach-Object {
    [IO.Path]::GetRelativePath($out,$_.FullName).Replace('\','/')
})
foreach ($page in $paths -like '*.html') {
    $markup = Get-Content -Raw -LiteralPath "$out/$page"
    foreach ($ref in [regex]::Matches($markup,'(?:href|src)="([^"]+)"')) {
        $url = $ref.Groups[1].Value
        if ($url.StartsWith('https://')) { continue }
        $uri = [uri]::new([uri]"https://example.invalid/Specula-public/$page",$url)
        $file = $uri.AbsolutePath -creplace '^/Specula-public/',''
        if ($file -cnotin $paths) { throw "Missing $url in $page" }
        if ($uri.Fragment -and !(Get-Content -Raw -LiteralPath "$out/$file").Contains('id="'+$uri.Fragment.Substring(1)+'"')) {
            throw "Missing anchor $url in $page"
        }
    }
}
Write-Output "Validated $($files.Count) guides and landing page in $out"
