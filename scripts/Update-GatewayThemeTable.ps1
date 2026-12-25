<#
.SYNOPSIS
Regenerates the Companion's built-in Gateway theme table from a pinned openclaw/openclaw ref.

.DESCRIPTION
The Gateway's themes.list returns built-in themes as descriptors only; their colors are a CSS
cascade in the Control UI (ui/src/styles/base.css plus ui/public/themes/<id>.css, with
color-mix() derivations). This script fetches those stylesheets at -UpstreamRef, resolves every
token the Companion uses (colors, the --font-body, --font-chat and --mono stacks, and the corner radii) in headless
Microsoft Edge for each theme and mode, and writes src/OpenClaw.Shared/Themes/BuiltinGatewayThemes.g.cs.
The resolver is src/OpenClaw.Shared/Themes/ThemeProbe.js, the same probe the Companion runs against the connected
Gateway's stylesheets, so the table and runtime resolution read the cascade identically.
Each theme's mascot, brand icon and working indicator come from BUILTIN_THEMES, resolved with upstream's
resolveThemeBranding defaults. The script fails when any token does not resolve or a branding value is unknown.
With -VerifyCatalog it checks the existing table's ordered descriptors and branding against that ref without running Edge.

It needs gh (authenticated for github.com) and Microsoft Edge. It writes only the output file and a
temporary directory it deletes afterwards.

.EXAMPLE
.\scripts\Update-GatewayThemeTable.ps1 -UpstreamRef 220ca12e0732ab599c5a9b6434ac699f6750728f
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string]$UpstreamRef,

    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\OpenClaw.Shared\Themes\BuiltinGatewayThemes.g.cs'),
    [switch]$VerifyCatalog
)

$ErrorActionPreference = 'Stop'
$repo = 'openclaw/openclaw'

function Get-UpstreamText([string]$path) {
    $text = gh api -H 'Accept: application/vnd.github.raw' "repos/$repo/contents/$path`?ref=$UpstreamRef"
    if ($LASTEXITCODE -ne 0) { throw "Failed to fetch $path at $UpstreamRef." }
    return ($text -join "`n")
}

function Find-Edge {
    foreach ($root in @(${env:ProgramFiles(x86)}, $env:ProgramFiles, $env:LOCALAPPDATA)) {
        if (-not $root) { continue }
        $candidate = Join-Path $root 'Microsoft\Edge\Application\msedge.exe'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    throw 'Microsoft Edge was not found.'
}

function ConvertTo-CSharpString([string]$value) {
    return '"' + ($value -replace '\\', '\\' -replace '"', '\"') + '"'
}

# Branding resolved with upstream resolveThemeBranding defaults; an unknown value fails the run so a new
# upstream option is handled deliberately rather than shipped as a fallback.
function Resolve-Branding([string]$id, [hashtable]$fields) {
    $mascot = $fields['mascot'] ?? 'claw'
    $brandIcon = $fields['brandIcon'] ?? ($mascot -ceq 'claw' ? 'claw' : 'mark')
    $working = $fields['workingIndicator'] ?? ($mascot -ceq 'claw' ? 'claw' : 'dots')
    if ($mascot -cnotin 'claw', 'none') { throw "Built-in theme $id has an unknown mascot '$mascot'." }
    if ($brandIcon -cnotin 'claw', 'mark') { throw "Built-in theme $id has an unknown brand icon '$brandIcon'." }
    if ($working -cnotin 'claw', 'dots', 'brand', 'none') { throw "Built-in theme $id has an unknown working indicator '$working'." }
    return [pscustomobject]@{ Mascot = $mascot; BrandIcon = $brandIcon; WorkingIndicator = $working }
}

# Newer protocol revisions re-export the array and apply branding outside the descriptors.
# Read only the known literal branch and mapping, never evaluate TypeScript or follow arbitrary imports.
$themeSource = Get-UpstreamText 'packages/gateway-protocol/src/theme.ts'
$split = $themeSource -cmatch '(?m)^export \{ BUILTIN_THEMES \} from "\./theme-builtins\.js";\s*$'
$overrideIds = @()
if ($split) {
    $themeSource = Get-UpstreamText 'packages/gateway-protocol/src/theme-builtins.ts'
    $brandingSource = Get-UpstreamText 'packages/gateway-protocol/src/theme-builtin-branding.ts'
    # Non-overridden entries depend on the same defaults as Resolve-Branding above.
    $defaults = @'
const mascot = source?.mascot ?? "claw";
return {
  mascot,
  brandName: source?.brandName ?? "OpenClaw",
  brandIcon: source?.brandIcon ?? (mascot === "claw" ? "claw" : "mark"),
  workingIndicator: source?.workingIndicator ?? (mascot === "claw" ? "claw" : "dots"),
'@
    $resolver = [regex]::Match($brandingSource, '(?m)^export function resolveThemeBranding\([^{]+\): ThemeBranding \{(?<body>[^;]+;[^;]+);\s*\}')
    if (-not ($resolver.Groups['body'].Value.Trim() -replace '\s+', ' ').StartsWith(
        ($defaults -replace '\s+', ' '), [StringComparison]::Ordinal)) {
        throw 'Unsupported resolveThemeBranding defaults in theme-builtin-branding.ts.'
    }
    $overridePattern = @'
(?mx)^export\ function\ builtinThemeBrandingOverrides\(theme:\ ThemeId\ \|\ "custom"\)\s*\{
    \s*if\s*\(theme\s*===\s*"(?<id>[a-z0-9-]+)"(?:\s*\|\|\s*theme\s*===\s*"(?<id>[a-z0-9-]+)")*\)\s*\{
    \s*return\s*\{\s*mascot:\s*"(?<mascot>[a-z]+)",\s*brandIcon:\s*"(?<brandIcon>[a-z]+)",
    \s*workingIndicator:\s*"(?<working>[a-z]+)",\s*lobsterdex:\s*false,?\s*\}\s*as\s+const;
    \s*\}\s*return\s+undefined;\s*\}\s*\z
'@
    $branch = [regex]::Match($brandingSource, $overridePattern)
    if (-not $branch.Success) { throw 'Unsupported builtinThemeBrandingOverrides in theme-builtin-branding.ts.' }
    $overrideIds = @($branch.Groups['id'].Captures | ForEach-Object Value)
    $overrideFields = @{
        mascot = $branch.Groups['mascot'].Value
        brandIcon = $branch.Groups['brandIcon'].Value
        workingIndicator = $branch.Groups['working'].Value
    }
}

$catalog = [regex]::Match($themeSource, '(?m)^(?:export )?const BUILTIN_THEMES(?:: readonly ThemeDescriptor\[\])?\s*=\s*(?:/\* @__PURE__ \*/\s*)?(?<mapped>\()?\s*\[(?<entries>[^\]]*)\](?<tail>[^;]*);')
if (-not $catalog.Success) { throw 'Unsupported BUILTIN_THEMES declaration.' }
$mapping = ''
if ($catalog.Groups['mapped'].Success) {
    $brandingArgument = $split ? ' builtinThemeBrandingOverrides(theme.id),' : ''
    $mapping = 'satisfies Array<Omit<ThemeDescriptor, "source" | "modes">> ).map<ThemeDescriptor>((theme) => ' +
        "Object.assign(theme,$brandingArgument " + '{ source: "builtin", modes: ["light", "dark"], ' +
        '} satisfies Pick<ThemeDescriptor, "source" | "modes">), )'
}
if (($catalog.Groups['tail'].Value.Trim() -replace '\s+', ' ') -cne $mapping -or
    ($split -and (-not $mapping -or $themeSource -cnotmatch '(?m)^import \{ builtinThemeBrandingOverrides \} from "\./theme-builtin-branding\.js";\r?$' -or
        $themeSource.Substring($catalog.Index + $catalog.Length).Trim()))) {
    throw 'Unsupported BUILTIN_THEMES branding mapping.'
}

# Consume the entire array: skipping a malformed entry or borrowing a field from its neighbor is not safe.
$entries = $catalog.Groups['entries'].Value.Trim()
$entryPattern = '\G\{\s*(?<fields>[^{}]+)\}\s*(?:,\s*|\z)'
$fieldPattern = '\G(?:(?<key>id|name|description|mascot|brandIcon|workingIndicator):\s*"(?<value>[^"\\\r\n]*)"|(?<key>lobsterdex):\s*false)\s*(?:,\s*|\z)'
$offset = 0
$themes = @(foreach ($entry in [regex]::Matches($entries, $entryPattern)) {
    $offset += $entry.Length
    $text = $entry.Groups['fields'].Value.Trim()
    $fields = @{}
    $consumed = 0
    foreach ($field in [regex]::Matches($text, $fieldPattern)) {
        $consumed += $field.Length
        $key = $field.Groups['key'].Value
        if ($fields.ContainsKey($key)) { throw "Unsupported BUILTIN_THEMES duplicate field '$key'." }
        $fields[$key] = $field.Groups['value'].Value
    }
    $id = $fields['id']
    if ($consumed -ne $text.Length -or -not $id -or $id -cnotmatch '^[a-z0-9-]+$' -or -not $fields['name'] -or
        -not $fields.ContainsKey('description') -or ($split -and $fields.Count -ne 3)) {
        throw "Unsupported BUILTIN_THEMES entry '$id'."
    }
    [pscustomobject]@{
        Id = $id; Name = $fields['name']; Description = $fields['description']
        Branding = if ($id -cin $overrideIds) { Resolve-Branding $id $overrideFields } else { Resolve-Branding $id $fields }
    }
})
if ($offset -ne $entries.Length -or $themes.Count -lt 1) { throw 'Unsupported BUILTIN_THEMES array.' }

$idSource = Get-UpstreamText 'packages/gateway-protocol/src/theme-ids.ts'
$idBlock = [regex]::Match($idSource, '(?m)^(?:export )?const BUILTIN_THEME_IDS\s*=\s*\[\s*"(?<id>[a-z0-9-]+)"(?:\s*,\s*"(?<id>[a-z0-9-]+)")*\s*,?\s*\](?: as const)?;')
$builtinIds = @($idBlock.Groups['id'].Captures | ForEach-Object Value)
$descriptorIds = @($themes | ForEach-Object Id)
if (($builtinIds -join ',') -cne ($descriptorIds -join ',') -or @($builtinIds | Sort-Object -Unique).Count -ne $builtinIds.Count) {
    throw "BUILTIN_THEME_IDS ($($builtinIds -join ',')) and BUILTIN_THEMES ($($descriptorIds -join ',')) disagree."
}
foreach ($id in $overrideIds) {
    if ($id -cnotin $builtinIds) { throw "Unknown builtinThemeBrandingOverrides id '$id'." }
}

function Get-CatalogLines($theme) {
    "        new($(ConvertTo-CSharpString $theme.Id), $(ConvertTo-CSharpString $theme.Name),"
    "            $(ConvertTo-CSharpString $theme.Description),"
    $branding = $theme.Branding
    "            Mascot: $(ConvertTo-CSharpString $branding.Mascot), BrandIcon: $(ConvertTo-CSharpString $branding.BrandIcon), WorkingIndicator: $(ConvertTo-CSharpString $branding.WorkingIndicator),"
}

if ($VerifyCatalog) {
    $lines = Get-Content -LiteralPath $OutputPath
    $actual = @(for ($i = 0; $i -lt $lines.Length; $i++) {
        if ($lines[$i] -cmatch '^        new\(') { $lines[$i..($i + 2)] }
    })
    $expected = @(foreach ($theme in $themes) { Get-CatalogLines $theme })
    if (($actual -join "`n") -cne ($expected -join "`n")) {
        throw "Theme table inventory or branding differs from upstream $UpstreamRef. Regenerate the table."
    }
    Write-Host "Verified $($themes.Count) built-in theme descriptors at $UpstreamRef."
    return
}

# Theme ids map to data-theme aliases exactly as ui/src/app/theme.ts resolveTheme() does.
# The core styles come first; each theme file is its own sheet, marked so ThemeProbe.js can place its geometry rule
# between them exactly as the Companion's runtime probe document does.
$sheets = [System.Collections.Generic.List[string]]::new()
$sheets.Add((Get-UpstreamText 'ui/src/styles/base.css'))
$themeSheets = [System.Collections.Generic.List[string]]::new()
foreach ($theme in $themes) {
    if ($theme.Id -eq 'claw') { continue }
    $themeSheets.Add((Get-UpstreamText "ui/public/themes/$($theme.Id).css"))
}

# A built-in whose stylesheet has no rule for its data-theme value would silently resolve to the base (claw)
# palette, so each one must be targeted by name.
$cssSource = (@($sheets) + @($themeSheets)) -join "`n"
foreach ($theme in $themes) {
    if ($theme.Id -eq 'claw') { continue }
    $family = if ($theme.Id -eq 'knot') { 'openknot' } else { $theme.Id }
    foreach ($alias in @($family, "$family-light")) {
        if ($cssSource -notmatch "\[data-theme=[`"']?$([regex]::Escape($alias))[`"']?\]") {
            throw "No stylesheet rule targets data-theme=`"$alias`" for built-in theme $($theme.Id)."
        }
    }
}
function ConvertTo-StyleElement([string]$sheet, [string]$attributes) {
    return "<style$attributes>`n" + ($sheet -replace '</style', '<\/style') + "`n</style>"
}
$styleElements = @($sheets | ForEach-Object { ConvertTo-StyleElement $_ '' }) +
    @($themeSheets | ForEach-Object { ConvertTo-StyleElement $_ ' data-openclaw-theme-sheet' })
$probeScript = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\src\OpenClaw.Shared\Themes\ThemeProbe.js'))
$probeThemes = ($themes | ForEach-Object { "'$($_.Id)'" }) -join ','

$html = @"
<!doctype html>
<html><head><meta charset="utf-8">
$($styleElements -join "`n")
</head><body><pre id="out"></pre><script>
$probeScript
</script><script>
document.getElementById('out').textContent = JSON.stringify(openclawThemeProbe.resolve([$probeThemes]));
</script></body></html>
"@

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("openclaw-theme-table-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $page = Join-Path $work 'probe.html'
    [System.IO.File]::WriteAllText($page, $html, [System.Text.UTF8Encoding]::new($false))
    $edge = Find-Edge
    $profile = Join-Path $work 'profile'
    $stdout = Join-Path $work 'dom.html'
    # msedge.exe is a GUI-subsystem binary: --dump-dom output reaches only a redirected handle.
    $edgeArgs = @('--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
        '--disable-sync', '--disable-extensions', '--disable-background-networking',
        "--user-data-dir=`"$profile`"", '--virtual-time-budget=5000', '--dump-dom', ([uri]$page).AbsoluteUri)
    $process = Start-Process -FilePath $edge -ArgumentList $edgeArgs -RedirectStandardOutput $stdout `
        -RedirectStandardError (Join-Path $work 'edge.log') -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Edge exited with $($process.ExitCode)." }
    $dom = [System.IO.File]::ReadAllText($stdout)
    $payload = [regex]::Match($dom, '<pre id="out">(?<json>[\s\S]*?)</pre>').Groups['json'].Value
    if (-not $payload) { throw 'Edge produced no probe output.' }
    $parsed = [System.Net.WebUtility]::HtmlDecode($payload) | ConvertFrom-Json
    if ($parsed.failures.Count -gt 0) { throw "Unresolved theme tokens: $($parsed.failures -join '; ')" }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

$out = [System.Text.StringBuilder]::new()
[void]$out.AppendLine('// <auto-generated>')
[void]$out.AppendLine("// Generated by scripts/Update-GatewayThemeTable.ps1 from openclaw/openclaw@$UpstreamRef.")
[void]$out.AppendLine('// Do not edit by hand; rerun the script with a new -UpstreamRef instead.')
[void]$out.AppendLine('// </auto-generated>')
[void]$out.AppendLine()
[void]$out.AppendLine('namespace OpenClaw.Shared.Themes;')
[void]$out.AppendLine()
[void]$out.AppendLine('public static partial class BuiltinGatewayThemes')
[void]$out.AppendLine('{')
[void]$out.AppendLine("    /// <summary>The openclaw/openclaw commit these palettes were resolved from.</summary>")
[void]$out.AppendLine("    public const string UpstreamRef = `"$UpstreamRef`";")
[void]$out.AppendLine()
[void]$out.AppendLine('    private static readonly BuiltinTheme[] Data =')
[void]$out.AppendLine('    [')
foreach ($theme in $themes) {
    foreach ($line in Get-CatalogLines $theme) { [void]$out.AppendLine($line) }
    foreach ($mode in @('light', 'dark')) {
        $palette = $parsed.result.($theme.Id).$mode
        $label = if ($mode -eq 'light') { 'Light' } else { 'Dark' }
        # Fields in ThemeProbe.js order (colors, radii, fonts); radii are its only numbers.
        $values = @($palette.PSObject.Properties | ForEach-Object {
            $value = if ($_.Value -is [string]) { ConvertTo-CSharpString $_.Value }
                else { ([double]$_.Value).ToString('0.###', [Globalization.CultureInfo]::InvariantCulture) }
            "$($_.Name): $value"
        })
        $terminator = if ($mode -eq 'light') { ',' } else { '),' }
        [void]$out.AppendLine("            $($label): new(")
        [void]$out.AppendLine("                " + ($values -join ",`n                ") + ")$terminator")
    }
}
[void]$out.AppendLine('    ];')
[void]$out.AppendLine('}')

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)
[System.IO.File]::WriteAllText($resolvedOutput, $out.ToString().Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))
Write-Host "Wrote $($themes.Count) built-in themes to $resolvedOutput"
