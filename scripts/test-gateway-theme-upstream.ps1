#Requires -Version 7.4
# Tests the theme-table sync's release resolution (scripts/GatewayThemeUpstream.psm1) with faked GitHub replies and
# payload metadata: the latest stable packaging release maps to the Gateway commit in its payload (not its tag), and
# every unresolvable step fails clearly. Payload download and verification are covered by
# test-gateway-packaged-release.ps1. Run with ./scripts/test-gateway-theme-upstream.ps1; no network or credentials.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'GatewayPackagedRelease.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'GatewayThemeUpstream.psm1') -Force
$packaging = Get-Module GatewayPackagedRelease
$upstream = Get-Module GatewayThemeUpstream
$script:passed = 0

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
    $script:passed++
}
function Assert-Throws([scriptblock]$Action, [string]$Expected) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        $script:passed++
        return
    }
    throw "Expected failure containing '$Expected'."
}

# A packaging release may ship an earlier Gateway than its own version, as v2026.9.9-msix.0 does here.
$release = @{
    tag_name = 'v2026.9.9-msix.0'; draft = $false; prerelease = $false; target_commitish = 'main'
    assets = @(@{
        name = 'OpenClawGateway-2026.9.9-msix.0-x64.msix'
        browser_download_url = 'https://github.com/openclaw/openclaw-windows-packaging/releases/download/v2026.9.9-msix.0/OpenClawGateway-2026.9.9-msix.0-x64.msix'
        digest = 'sha256:' + ('e' * 64)
    })
}
& $packaging {
    param($Release)
    $script:release = $Release
    function script:Invoke-PackagingApi([string]$Path) {
        if ($Path.StartsWith('releases/')) { return $script:release }
        return @{ object = @{ type = 'commit'; sha = 'b' * 40 } }
    }
} $release

$build = @{ version = '2026.8.20'; gatewayCommit = 'd' * 40 }
& $upstream {
    param($Build)
    $script:build = $Build
    $script:payloadRequests = [System.Collections.Generic.List[string]]::new()
    function script:Get-PackagedGatewayBuild([object]$Release, [string]$CacheDirectory) {
        $script:payloadRequests.Add("$($Release.packagingRelease)|$($Release.assetSha256)|$CacheDirectory")
        if (-not $script:build) { throw 'Packaged Gateway package and build identities do not agree.' }
        [pscustomobject]$script:build
    }
    function script:Invoke-UpstreamApi([string]$Path) {
        if ($Path -cmatch '\Acommits/(?<sha>d{40})\z') { return @{ sha = $Matches['sha'] } }
        throw "Cannot read openclaw/openclaw metadata: $Path."
    }
} $build

$cache = [IO.Path]::GetTempPath()
$table = Join-Path $cache ("theme-table-" + [guid]::NewGuid().ToString('N') + '.g.cs')
try {
    Set-Content -LiteralPath $table -Value "    public const string UpstreamRef = `"$('c' * 40)`";"

    $state = Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache
    Assert-True ($state.packagingRelease -ceq 'v2026.9.9-msix.0' -and $state.gatewayVersion -ceq '2026.8.20') 'The latest stable release reports the Gateway it ships.'
    Assert-True ($state.upstreamRef -ceq ('d' * 40) -and -not $state.upToDate) 'The payload commit, not the packaging tag, is compared with the table.'
    Assert-True ((& $upstream { $script:payloadRequests[0] }) -ceq "v2026.9.9-msix.0|$('e' * 64)|$cache") 'The verified release asset is read from the cache directory.'

    Set-Content -LiteralPath $table -Value "    public const string UpstreamRef = `"$('d' * 40)`";"
    Assert-True (Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache).upToDate 'A matching table is reported up to date.'

    $build.gatewayCommit = 'f' * 40
    Assert-Throws { Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache } "commits/$('f' * 40)"
    $build.gatewayCommit = 'd' * 40

    $release.prerelease = $true
    Assert-Throws { Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache } 'non-prerelease'
    $release.prerelease = $false

    & $upstream { $script:build = $null }
    Assert-Throws { Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache } 'build identities do not agree'
    & $upstream { param($Build) $script:build = $Build } $build

    Set-Content -LiteralPath $table -Value '// no reference'
    Assert-Throws { Resolve-GatewayThemeUpstream -TablePath $table -CacheDirectory $cache } 'No UpstreamRef'

    # A new upstream theme can carry its own circular geometry. Exercise the real Edge generator,
    # not a mock of its computed colors, radii or catalog. All source reads are local fixtures.
    $protocol = @'
const BUILTIN_THEMES = [
  { id: "claw", name: "Claw", description: "Default" },
  { id: "fixture", name: "Fixture",
    mascot: "none",
    description: "Custom corners" }
];
'@
    $ids = 'const BUILTIN_THEME_IDS = ["claw", "fixture"];'
    function gh {
        $global:LASTEXITCODE = 0
        if (-not $args[-1].EndsWith("?ref=$('d' * 40)")) { throw "Unexpected ref: $($args[-1])" }
        switch (($args[-1] -split '\?')[0]) {
            'repos/openclaw/openclaw/contents/packages/gateway-protocol/src/theme.ts' { $protocol }
            'repos/openclaw/openclaw/contents/packages/gateway-protocol/src/theme-ids.ts' { $ids }
            'repos/openclaw/openclaw/contents/packages/gateway-protocol/src/theme-builtins.ts' { $builtins }
            'repos/openclaw/openclaw/contents/packages/gateway-protocol/src/theme-builtin-branding.ts' { $overrides }
            'repos/openclaw/openclaw/contents/ui/src/styles/base.css' {
                $tokens = 'bg bg-content bg-accent card popover bg-hover text text-strong muted border border-strong accent accent-hover accent-foreground primary primary-foreground ring destructive danger ok warn info chat-composer-surface inline-code-bg bg-elevated panel accent-subtle'.Split()
                ':root {' + (($tokens | ForEach-Object { "--${_}:#123456;" }) -join '') +
                    '--radius-sm:6;--radius-md:10;--openclaw-corner-radius-scale:1;--font-body:Inter;--font-chat:Inter;--mono:monospace;} ' +
                    '@supports (corner-shape: superellipse(1.5)) { :root { --openclaw-corner-radius-scale:1.25; } }'
            }
            'repos/openclaw/openclaw/contents/ui/public/themes/fixture.css' {
                '[data-theme="fixture"],[data-theme="fixture-light"] { --radius-sm:2; --radius-md:4; --openclaw-corner-radius-scale:.25; }'
            }
            default { throw "Unexpected fixture request: $($args[-1])" }
        }
    }
    $generator = Join-Path $PSScriptRoot 'Update-GatewayThemeTable.ps1'
    $options = @{ UpstreamRef = 'd' * 40; OutputPath = $table }
    & $generator @options
    $generated = Get-Content -Raw -LiteralPath $table
    Assert-True ([regex]::Matches($generated, 'RadiusSm: 6,\s+RadiusMd: 10,\s+CornerScale: 1,').Count -eq 2) 'Both default modes use circular geometry, not the Edge squircle scale.'
    Assert-True ([regex]::Matches($generated, 'RadiusSm: 2,\s+RadiusMd: 4,\s+CornerScale: 0.25,').Count -eq 2) 'Both modes of a new theme retain its custom corners.'
    & $generator @options -VerifyCatalog

    # Dropping just the line break would turn the continuation into a Unicode escape.
    $inline = $protocol
    Set-Content -LiteralPath $table -Value $generated.Replace('Custom corners', 'Open&Claw')
    foreach ($lineBreak in @("`n", "`r`n", "`r", "`u{2028}", "`u{2029}")) {
        $protocol = $inline.Replace('Custom corners', ('Open\' + $lineBreak + 'u0026Claw'))
        Assert-Throws { & $generator @options -VerifyCatalog } 'unsupported theme line continuation'
    }

    # Independent expectations catch losing either ID from the shared override branch.
    $expectedCatalog = @'
        new("claw", "Claw",
            "Default",
            Mascot: "claw", BrandIcon: "claw", WorkingIndicator: "claw",
        new("phosphor", "Phosphor",
            "Green terminal",
            Mascot: "none", BrandIcon: "mark", WorkingIndicator: "dots",
        new("crt", "CRT",
            "Retro console",
            Mascot: "none", BrandIcon: "mark", WorkingIndicator: "dots",
'@
    Set-Content -LiteralPath $table -Value $expectedCatalog
    $protocol = 'export { BUILTIN_THEMES } from "./theme-builtins.js";'
    $ids = 'export const BUILTIN_THEME_IDS = ["claw", "phosphor", "crt"] as const;'
    $builtins = @'
import { builtinThemeBrandingOverrides } from "./theme-builtin-branding.js";
import type { ThemeDescriptor } from "./theme.js";
export const BUILTIN_THEMES: readonly ThemeDescriptor[] = /* @__PURE__ */ (
  [
    { id: "claw", name: "Claw", description: "Default" },
    { id: "phosphor", name: "Phosphor", description: "Green terminal" },
    { id: "crt", name: "CRT", description: "Retro console" },
  ] satisfies Array<Omit<ThemeDescriptor, "source" | "modes">>
).map<ThemeDescriptor>((theme) =>
  Object.assign(theme, builtinThemeBrandingOverrides(theme.id), {
    source: "builtin",
    modes: ["light", "dark"],
  } satisfies Pick<ThemeDescriptor, "source" | "modes">),
);
'@
    $overrides = @'
const DEFAULT_THEME_CRITTERS: readonly ThemeCritterId[] = [];
export function resolveThemeBranding(
  source: Pick<ThemeDescriptor,
    | "mascot" | "brandName" | "brandIcon" | "workingIndicator" | "lobsterdex"
    | "communityLinks" | "workingPhrases" | "critters" | "avatarHat" | "artwork"
  > | undefined,
): ThemeBranding {
  const mascot = source?.mascot ?? "claw";
  return {
    mascot,
    brandName: source?.brandName ?? "OpenClaw",
    brandIcon: source?.brandIcon ?? (mascot === "claw" ? "claw" : "mark"),
    workingIndicator: source?.workingIndicator ?? (mascot === "claw" ? "claw" : "dots"),
    lobsterdex: source?.lobsterdex ?? true,
    communityLinks: source?.communityLinks ?? true,
    workingPhrases: source?.workingPhrases,
    critters: source?.critters ?? DEFAULT_THEME_CRITTERS,
    avatarHat: source?.avatarHat,
    ...(source?.artwork ? { artwork: source.artwork } : {}),
  };
}

export function builtinThemeBrandingOverrides(theme: ThemeId | "custom") {
  if (theme === "phosphor" || theme === "crt") {
    return {
      mascot: "none",
      brandIcon: "mark",
      workingIndicator: "dots",
      lobsterdex: false,
    } as const;
  }
  return undefined;
}
'@
    & $generator @options -VerifyCatalog
    $validOverrides = $overrides
    $validBuiltins = $builtins
    $validProtocol = $protocol
    $validIds = $ids

    # Formatting outside a literal is insignificant, including in the mapper and override helper.
    $protocol = "export {BUILTIN_THEMES} from './theme-builtins.js';"
    $builtins = $validBuiltins.Replace('import { builtinThemeBrandingOverrides }', 'import {builtinThemeBrandingOverrides}').
        Replace('BUILTIN_THEMES: readonly ThemeDescriptor[]', 'BUILTIN_THEMES : readonly ThemeDescriptor [ ]').
        Replace('theme, builtinThemeBrandingOverrides(theme.id),', "theme,`n    builtinThemeBrandingOverrides( theme.id ),").
        Replace('["light", "dark"],', '["light","dark",]')
    $builtins = $builtins -creplace '^(import [^\r\n]+)\r?\n(import type [^\r\n]+)', "`$2`n`$1"
    $overrides = $validOverrides.Replace('source?.mascot ?? "claw"', 'source?.mascot??"claw"').
        Replace('theme: ThemeId | "custom"', 'theme : ThemeId|"custom"').Replace('brandIcon: "mark"', 'brandIcon : "mark"')
    $ids = "export const BUILTIN_THEME_IDS=['claw','phosphor','crt',] as const;"
    & $generator @options -VerifyCatalog
    $protocol = $validProtocol
    $ids = $validIds
    $overrides = $validOverrides

    $builtins = $validBuiltins.Replace('name: "Claw"', 'name: ''A "Claw" [v2] \u0026 it\''s''').
        Replace('description: "Default"', 'description: "Claw\''s {x}, ];  // \"quoted\" \\ path: [ok]!"')
    $literalTable = $expectedCatalog.Replace('new("claw", "Claw",', 'new("claw", "A \"Claw\" [v2] & it''s",').
        Replace('"Default",', '"Claw''s {x}, ];  // \"quoted\" \\ path: [ok]!",')
    Set-Content -LiteralPath $table -Value $literalTable
    & $generator @options -VerifyCatalog
    Set-Content -LiteralPath $table -Value $expectedCatalog
    $builtins = $validBuiltins

    $overrides = $validOverrides.Replace('workingIndicator: "dots"', 'workingIndicator: "brand"')
    Assert-Throws { & $generator @options -VerifyCatalog } 'inventory or branding differs'
    $overrides = $validOverrides.Replace('source?.mascot ?? "claw"', 'source?.mascot ?? "none"')
    Assert-Throws { & $generator @options -VerifyCatalog } 'unsupported resolveThemeBranding'
    $overrides = $validOverrides.Replace(' : "dots"),', ' : "dots"), ...otherBranding,')
    Assert-Throws { & $generator @options -VerifyCatalog } 'unsupported resolveThemeBranding'
    $overrides = $validOverrides.Replace('theme === "crt"', 'theme === "missing"')
    Assert-Throws { & $generator @options -VerifyCatalog } 'unknown builtinThemeBrandingOverrides id'
    foreach ($overrides in @(
        $validOverrides.Replace('theme === "crt"', 'isSpecial(theme)'),
        $validOverrides.Replace('return undefined;', 'return getOtherBranding();'),
        $validOverrides.Replace('brandIcon: "mark",', ''),
        $validOverrides.Replace('workingIndicator: "dots"', 'workingIndicator: indicator'),
        $validOverrides.Replace('lobsterdex: false,', 'lobsterdex: false, ...otherBranding,'),
        $validOverrides.Replace('    return {', "    return /* comment */`n    {")
    )) {
        Assert-Throws { & $generator @options -VerifyCatalog } 'unsupported builtinThemeBrandingOverrides'
    }
    $overrides = $validOverrides.Replace('workingIndicator: "dots"', 'workingIndicator: "spinner"')
    Assert-Throws { & $generator @options -VerifyCatalog } 'unknown working indicator'
    $overrides = $validOverrides
    foreach ($builtins in @(
        $validBuiltins.Replace('builtinThemeBrandingOverrides(theme.id),', ''),
        $validBuiltins.Replace('description: "Default"', 'description: getDescription()'),
        $validBuiltins.Replace('name: "Claw"', 'name: "Claw\q"'),
        $validBuiltins.Replace('name: "Claw"', 'name: "Claw\u000a"'),
        $validBuiltins.Replace('name: "Claw"', 'name: "Claw" + suffix'),
        $validBuiltins.Replace('name: "Claw"', 'name: "Claw", mascot: "none"'),
        $validBuiltins.Replace('] satisfies Array', '...extraThemes] satisfies Array')
    )) {
        Assert-Throws { & $generator @options -VerifyCatalog } 'unsupported BUILTIN_THEMES'
    }
    $builtins = $validBuiltins
    $ids = 'const BUILTIN_THEME_IDS = ["claw", "crt", "phosphor"];'
    Assert-Throws { & $generator @options -VerifyCatalog } 'disagree'
    $ids = $validIds
    foreach ($damaged in @(
        $expectedCatalog.Replace('        new("crt", "CRT",', '        new("other", "Other",'),
        $expectedCatalog.Replace('Mascot: "none", BrandIcon: "mark", WorkingIndicator: "dots"', 'Mascot: "claw", BrandIcon: "claw", WorkingIndicator: "claw"')
    )) {
        Set-Content -LiteralPath $table -Value $damaged
        Assert-Throws { & $generator @options -VerifyCatalog } 'inventory or branding differs'
    }
}
finally {
    Remove-Item -LiteralPath $table -ErrorAction SilentlyContinue
}

Write-Host "Gateway theme upstream tests passed: $script:passed assertions."