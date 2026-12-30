<#
.SYNOPSIS
    Validates the named custom Windows proof-pool inventory.

.DESCRIPTION
    Uses PowerShell's built-in JSON Schema support, then applies repository
    invariants that JSON Schema cannot express: unique command IDs, existing
    repository entry points, nonzero test guards, and cross-file documentation
    parity.
#>

[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string]$InventoryPath,
    [string]$SchemaPath,
    [switch]$ForceFallback
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $scriptRoot
}
$repoRootPath = [System.IO.Path]::GetFullPath($RepoRoot)
if ([string]::IsNullOrWhiteSpace($InventoryPath)) {
    $InventoryPath = Join-Path $repoRootPath ".github\proof-pools.json"
}
if ([string]::IsNullOrWhiteSpace($SchemaPath)) {
    $SchemaPath = Join-Path $repoRootPath ".github\proof-pools.schema.json"
}

foreach ($path in @($InventoryPath, $SchemaPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Proof-pool validation input does not exist: $path"
    }
}

$testJson = Get-Command Test-Json -ErrorAction SilentlyContinue
$supportedSchemaKeywords = @(
    '$ref',
    '$schema',
    '$id',
    'title',
    'description',
    'type',
    'const',
    'enum',
    'additionalProperties',
    'required',
    'properties',
    'items',
    'minItems',
    'uniqueItems',
    'minLength',
    'pattern',
    'definitions'
)

function Get-JsonProperty {
    param(
        [AllowNull()][object]$Value,
        [Parameter(Mandatory = $true)][string]$Name
    )

    if ($null -eq $Value) {
        return $null
    }
    return @($Value.PSObject.Properties | Where-Object {
        [string]::Equals(
            $_.Name,
            $Name,
            [System.StringComparison]::Ordinal)
    }) | Select-Object -First 1
}

function Compare-JsonValue {
    param(
        [AllowNull()][object]$Left,
        [AllowNull()][object]$Right
    )

    $leftJson = ConvertTo-Json -InputObject $Left -Depth 100 -Compress
    $rightJson = ConvertTo-Json -InputObject $Right -Depth 100 -Compress
    return $leftJson -ceq $rightJson
}

function Resolve-RepositoryFile {
    param(
        [Parameter(Mandatory = $true)][string]$RelativePath,
        [Parameter(Mandatory = $true)][string]$Context
    )

    $candidate = [System.IO.Path]::GetFullPath(
        (Join-Path $repoRootPath $RelativePath))
    $repoPrefix = $repoRootPath.TrimEnd("\") + "\"
    if (-not $candidate.StartsWith(
            $repoPrefix,
            [System.StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "$Context is not a repository file: $RelativePath"
    }

    $currentPath = $repoRootPath
    $relativeCandidate = $candidate.Substring($repoPrefix.Length)
    foreach ($segment in $relativeCandidate.Split("\")) {
        $currentPath = Join-Path $currentPath $segment
        $item = Get-Item -LiteralPath $currentPath -Force
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "$Context traverses a reparse point: $RelativePath"
        }
    }

    return $candidate
}

function Test-SafeRepositoryCommandElement {
    param(
        [Parameter(Mandatory = $true)]
        [System.Management.Automation.Language.CommandElementAst]$Element
    )

    if ($Element -is [System.Management.Automation.Language.CommandParameterAst]) {
        if ($null -eq $Element.Argument) {
            return $true
        }
        return Test-SafeRepositoryCommandElement -Element $Element.Argument
    }
    if ($Element -is [System.Management.Automation.Language.StringConstantExpressionAst] -or
        $Element -is [System.Management.Automation.Language.ConstantExpressionAst]) {
        return $true
    }
    if ($Element -is [System.Management.Automation.Language.ExpandableStringExpressionAst]) {
        return @($Element.NestedExpressions).Count -eq 0
    }
    if ($Element -is [System.Management.Automation.Language.VariableExpressionAst]) {
        return $Element.VariablePath.UserPath.StartsWith(
            "env:",
            [System.StringComparison]::OrdinalIgnoreCase)
    }
    return $false
}

function Get-SingleRepositoryCommandAst {
    param(
        [Parameter(Mandatory = $true)][string]$CommandText
    )

    $tokens = $null
    $parseErrors = $null
    $scriptAst = [System.Management.Automation.Language.Parser]::ParseInput(
        $CommandText,
        [ref]$tokens,
        [ref]$parseErrors)
    if (@($parseErrors).Count -ne 0) {
        return $null
    }

    $requirementsProperty = $scriptAst.PSObject.Properties["ScriptRequirements"]
    if ($null -ne $requirementsProperty -and
        $null -ne $requirementsProperty.Value) {
        return $null
    }
    if ($null -ne $scriptAst.ParamBlock -or
        $null -ne $scriptAst.DynamicParamBlock -or
        $null -ne $scriptAst.BeginBlock -or
        $null -ne $scriptAst.ProcessBlock -or
        @($scriptAst.UsingStatements).Count -ne 0 -or
        $null -ne $scriptAst.EndBlock.Traps) {
        return $null
    }
    $cleanBlockProperty = $scriptAst.PSObject.Properties["CleanBlock"]
    if ($null -ne $cleanBlockProperty -and
        $null -ne $cleanBlockProperty.Value) {
        return $null
    }

    $statements = @($scriptAst.EndBlock.Statements)
    if ($statements.Count -ne 1 -or
        $statements[0] -isnot [System.Management.Automation.Language.PipelineAst]) {
        return $null
    }

    $pipeline = $statements[0]
    $backgroundProperty = $pipeline.PSObject.Properties["Background"]
    if ($null -ne $backgroundProperty -and
        [bool]$backgroundProperty.Value) {
        return $null
    }

    $pipelineElements = @($pipeline.PipelineElements)
    if ($pipelineElements.Count -ne 1 -or
        $pipelineElements[0] -isnot [System.Management.Automation.Language.CommandAst]) {
        return $null
    }

    $directCommand = $pipelineElements[0]
    if ($directCommand.InvocationOperator -ne
        [System.Management.Automation.Language.TokenKind]::Unknown) {
        return $null
    }
    if (@($directCommand.Redirections).Count -ne 0) {
        return $null
    }
    return $directCommand
}

function Test-DirectRepositoryScriptCommand {
    param(
        [Parameter(Mandatory = $true)][string]$CommandText,
        [Parameter(Mandatory = $true)][string]$ExpectedPath
    )

    $directCommand = Get-SingleRepositoryCommandAst -CommandText $CommandText
    if ($null -eq $directCommand) {
        return $false
    }
    $commandElements = @($directCommand.CommandElements)
    if ($commandElements.Count -eq 0) {
        return $false
    }

    if (-not [string]::Equals(
            $commandElements[0].Extent.Text,
            $ExpectedPath,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        return $false
    }
    foreach ($commandElement in $commandElements | Select-Object -Skip 1) {
        if (-not (Test-SafeRepositoryCommandElement -Element $commandElement)) {
            return $false
        }
    }
    return $true
}

function Test-SafeRepositoryProjectBuildCommand {
    param(
        [Parameter(Mandatory = $true)][string]$CommandText,
        [Parameter(Mandatory = $true)][string]$ExpectedPath
    )

    $directCommand = Get-SingleRepositoryCommandAst -CommandText $CommandText
    if ($null -eq $directCommand) {
        return $false
    }

    $elements = @($directCommand.CommandElements)
    if ($elements.Count -lt 3 -or
        $elements[0] -isnot [System.Management.Automation.Language.StringConstantExpressionAst] -or
        $elements[1] -isnot [System.Management.Automation.Language.StringConstantExpressionAst] -or
        $elements[2] -isnot [System.Management.Automation.Language.StringConstantExpressionAst] -or
        $elements[0].Value -cnotin @("dotnet", "dotnet.exe") -or
        $elements[1].Value -cne "build" -or
        -not [string]::Equals(
            $elements[2].Value,
            $ExpectedPath,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        return $false
    }

    $allowedParameters = @(
        "c", "configuration",
        "r", "runtime",
        "o", "output"
    )
    $allowedLongParameters = @(
        "--configuration",
        "--runtime",
        "--output"
    )
    $index = 3
    while ($index -lt $elements.Count) {
        $parameter = $elements[$index]
        if ($parameter -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
            $parameter.Value -cin $allowedLongParameters) {
            if ($index + 1 -ge $elements.Count -or
                $elements[$index + 1] -is [System.Management.Automation.Language.CommandParameterAst] -or
                -not (Test-SafeRepositoryCommandElement -Element $elements[$index + 1])) {
                return $false
            }
            $index += 2
            continue
        }
        $parameterName = if ($parameter -is
            [System.Management.Automation.Language.CommandParameterAst]) {
            $parameter.ParameterName.TrimStart([char]'-')
        } else {
            ""
        }
        if ($parameter -isnot [System.Management.Automation.Language.CommandParameterAst] -or
            $parameterName -cnotin $allowedParameters) {
            return $false
        }
        if ($null -ne $parameter.Argument) {
            if (-not (Test-SafeRepositoryCommandElement -Element $parameter.Argument)) {
                return $false
            }
            $index++
            continue
        }
        if ($index + 1 -ge $elements.Count -or
            $elements[$index + 1] -is [System.Management.Automation.Language.CommandParameterAst] -or
            -not (Test-SafeRepositoryCommandElement -Element $elements[$index + 1])) {
            return $false
        }
        $index += 2
    }
    return $true
}

function Get-ConstantStringConcatenation {
    param($Expression)

    if ($null -eq $Expression) {
        return $null
    }
    if ($Expression -is [System.Management.Automation.Language.ParenExpressionAst]) {
        # An assignment or a pipeline chain is not a constant string. Read
        # PipelineElements only for a plain expression pipeline.
        $pipeline = $Expression.Pipeline
        if ($pipeline -isnot [System.Management.Automation.Language.PipelineAst]) {
            return $null
        }
        $elements = @($pipeline.PipelineElements)
        if ($elements.Count -ne 1 -or
            $elements[0] -isnot [System.Management.Automation.Language.CommandExpressionAst]) {
            return $null
        }
        return Get-ConstantStringConcatenation $elements[0].Expression
    }
    if ($Expression -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
        return [string]$Expression.Value
    }
    if ($Expression -is [System.Management.Automation.Language.BinaryExpressionAst] -and
        $Expression.Operator -eq [System.Management.Automation.Language.TokenKind]::Plus) {
        $left = Get-ConstantStringConcatenation $Expression.Left
        $right = Get-ConstantStringConcatenation $Expression.Right
        if ($null -eq $left -or $null -eq $right) {
            return $null
        }
        return $left + $right
    }
    return $null
}

function Test-AstContainsNode {
    param($Root, $Target)

    $node = $Target
    while ($null -ne $node) {
        if ([object]::ReferenceEquals($node, $Root)) {
            return $true
        }
        $node = $node.Parent
    }
    return $false
}

function Test-ConcatenationNamesCommand {
    param($Expression)

    $command = $Expression
    while ($null -ne $command -and $command -isnot [System.Management.Automation.Language.CommandAst]) {
        $command = $command.Parent
    }
    if ($null -eq $command) {
        return $false
    }

    $elements = @($command.CommandElements)
    if ($elements.Count -eq 0) {
        return $false
    }

    $operator = $command.InvocationOperator
    if ($operator -eq [System.Management.Automation.Language.TokenKind]::Ampersand -or
        $operator -eq [System.Management.Automation.Language.TokenKind]::Dot) {
        # A script block is the command. Statements inside it are checked
        # through their own commands, not as this call's executable name.
        if ($elements[0] -is [System.Management.Automation.Language.ScriptBlockExpressionAst]) {
            return $false
        }
        # Fold the command element itself. A lookup key inside that element,
        # such as $editors[('vs' + 'test.console.log')], is not the executable.
        $selector = Get-UnwrappedExpression $elements[0]
        if ($null -ne $selector -and
            $null -ne (Get-ConstantStringConcatenation $selector) -and
            (Test-AstContainsNode $selector $Expression)) {
            return $true
        }
        $literalName = $null
        if ($elements[0] -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
            $literalName = $elements[0].Value
        }
        return Test-WrapperSelectorContains $literalName $elements $Expression
    }

    return Test-WrapperSelectorContains $command.GetCommandName() $elements $Expression
}

function Get-UnwrappedExpression {
    param($Element)

    $node = $Element
    while ($node -is [System.Management.Automation.Language.ParenExpressionAst]) {
        $pipeline = $node.Pipeline
        if ($pipeline -isnot [System.Management.Automation.Language.PipelineAst]) {
            return $null
        }
        $parts = @($pipeline.PipelineElements)
        if ($parts.Count -ne 1 -or
            $parts[0] -isnot [System.Management.Automation.Language.CommandExpressionAst]) {
            return $null
        }
        $node = $parts[0].Expression
    }
    return $node
}

function Get-SelectorParameterNames {
    param([string]$CommandName)

    $names = @()
    foreach ($entry in @(Get-CommandParameterCatalog $CommandName)) {
        if ($entry.Name -notin @("FilePath", "Name")) {
            continue
        }
        $names += $entry.Name
        $names += @($entry.Aliases)
    }
    return $names
}

function Get-HashtableKeyNames {
    param($Hashtable)

    $names = @()
    foreach ($pair in @($Hashtable.KeyValuePairs)) {
        $key = $pair.Item1
        if ($key -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
            $names += $key.Value
        }
    }
    return $names
}

function Test-SplatHidesPositionalSelector {
    param($CommandAst, [string]$CommandName)

    # A visible splat binds the executable only when one of its keys is the
    # selector. @{Wait=$true} leaves the positional expression as FilePath.
    # A splat whose hashtable is not visible can still bind FilePath.
    $selectorNames = @(Get-SelectorParameterNames $CommandName)
    $splattedNames = @()
    foreach ($element in @($CommandAst.CommandElements)) {
        if ($element -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $element.Splatted) {
            $splattedNames += $element.VariablePath.UserPath
        }
    }
    if ($splattedNames.Count -eq 0) {
        return $false
    }

    $root = $CommandAst
    while ($null -ne $root.Parent) {
        $root = $root.Parent
    }
    $hide = $false
    foreach ($variableName in $splattedNames) {
        $latest = $null
        foreach ($assignment in @($root.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst]
        }, $true))) {
            if ($assignment.Extent.StartOffset -ge $CommandAst.Extent.StartOffset) {
                continue
            }
            $left = $assignment.Left
            if ($left -isnot [System.Management.Automation.Language.VariableExpressionAst]) {
                continue
            }
            if (-not $left.VariablePath.UserPath.Equals($variableName, [System.StringComparison]::OrdinalIgnoreCase)) {
                continue
            }
            $latest = $assignment
        }
        $right = $null
        if ($null -ne $latest) {
            $right = $latest.Right
            if ($right -is [System.Management.Automation.Language.CommandExpressionAst]) {
                $right = $right.Expression
            }
        }
        if ($right -isnot [System.Management.Automation.Language.HashtableAst]) {
            return $true
        }
        foreach ($key in @(Get-HashtableKeyNames $right)) {
            foreach ($selector in $selectorNames) {
                if ($key.Equals($selector, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $hide = $true
                }
            }
        }
    }
    return $hide
}

function Test-WrapperSelectorContains {
    param($CommandName, $Elements, $Expression)

    if ($null -eq (Get-CommandParameterCatalog $CommandName)) {
        return $false
    }

    # Named parameters bind before positionals, including ones written later
    # and values attached with -FilePath:value.
    $namedSelectorSeen = $false
    foreach ($element in $Elements) {
        if ($element -isnot [System.Management.Automation.Language.CommandParameterAst] -or
            -not (Resolve-SelectorParameter $CommandName $element.ParameterName)) {
            continue
        }
        $namedSelectorSeen = $true
        if ($null -ne $element.Argument -and (Test-SelectedConstantContains $element.Argument $Expression)) {
            return $true
        }
    }

    $selectorHiddenBySplat = Test-SplatHidesPositionalSelector $Elements[0].Parent $CommandName

    $boundToParameter = $false
    $boundSelectsTool = $false
    $usedPositional = $false
    for ($index = 1; $index -lt $Elements.Count; $index++) {
        $element = $Elements[$index]
        if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
            # An attached argument does not consume the next element.
            # A switch such as -Wait does not consume the next positional executable.
            # -Pa is PassThru on Windows PowerShell 5.1 and also matches PowerShell 7's
            # Path alias. An ambiguous spelling must not steal the next argument.
            # -F is FullyQualifiedModule on Windows PowerShell 5.1 and also matches
            # FuzzyMinimumDistance. Both take a value and neither names the tool,
            # so the next argument stays a module filter.
            # An unrecognized name such as -ProgressAction or -Type still takes a
            # value. The following positional expression is the executable.
            $resolved = Resolve-CommandParameter $CommandName $element.ParameterName
            $ambiguousFilter = $null -eq $resolved -and
                $null -eq $element.Argument -and
                (Test-AmbiguousNonSelectorValue $CommandName $element.ParameterName)
            $unknownValue = -not $ambiguousFilter -and
                $null -eq $resolved -and
                $null -eq $element.Argument -and
                @(Get-CommandParameterChoices $CommandName $element.ParameterName).Count -eq 0
            $boundToParameter = $ambiguousFilter -or $unknownValue -or (
                $null -ne $resolved -and
                -not (Test-SwitchParameter $CommandName $element.ParameterName) -and
                $null -eq $element.Argument)
            $boundSelectsTool = $boundToParameter -and
                -not $ambiguousFilter -and
                -not $unknownValue -and
                (Resolve-SelectorParameter $CommandName $element.ParameterName)
            continue
        }
        # CmdletSet (-Verb or -Noun) has no Name parameter. The first
        # positional value is ArgumentList, not the command being discovered.
        $selectsTool = $boundSelectsTool -or
            (-not $selectorHiddenBySplat -and -not $boundToParameter -and
                -not $usedPositional -and -not $namedSelectorSeen -and
                -not (Test-GetCommandCmdletSet $CommandName $Elements))
        if (-not $boundToParameter) {
            $usedPositional = $true
        }
        $boundToParameter = $false
        $boundSelectsTool = $false
        if ($selectsTool -and (Test-SelectedConstantContains $element $Expression)) {
            return $true
        }
    }
    return $false
}

function Get-CommonCommandParameters {
    # Common parameters are on every command. Switches do not take the next value.
    return @(
        @{ Name = "Debug"; Aliases = @("db"); Switch = $true; Common = $true },
        @{ Name = "Verbose"; Aliases = @("vb"); Switch = $true; Common = $true },
        @{ Name = "ErrorAction"; Aliases = @("ea"); Common = $true },
        @{ Name = "ErrorVariable"; Aliases = @("ev"); Common = $true },
        @{ Name = "WarningAction"; Aliases = @("wa"); Common = $true },
        @{ Name = "WarningVariable"; Aliases = @("wv"); Common = $true },
        @{ Name = "InformationAction"; Aliases = @("infa"); Common = $true },
        @{ Name = "InformationVariable"; Aliases = @("iv"); Common = $true },
        @{ Name = "OutVariable"; Aliases = @("ov"); Common = $true },
        @{ Name = "OutBuffer"; Aliases = @("ob"); Common = $true },
        @{ Name = "PipelineVariable"; Aliases = @("pv"); Common = $true },
        @{ Name = "WhatIf"; Aliases = @("wi"); Switch = $true; Common = $true },
        @{ Name = "Confirm"; Aliases = @("cf"); Switch = $true; Common = $true }
    )
}

function Get-CommandParameterCatalog {
    param([string]$CommandName)

    # Names and aliases from the Windows PowerShell 5.1 parameter sets.
    # A token binds only when it is a unique prefix of one of these labels.
    $common = @(Get-CommonCommandParameters)
    switch ($CommandName) {
        { $_ -in @("Start-Process", "start", "saps") } {
            return @(
                @{ Name = "ArgumentList"; Aliases = @("Args") },
                @{ Name = "Credential"; Aliases = @("RunAs") },
                # PowerShell 7.4. A named hashtable, not the executable.
                @{ Name = "Environment"; Aliases = @() },
                @{ Name = "FilePath"; Aliases = @("PSPath", "Path") },
                @{ Name = "LoadUserProfile"; Aliases = @("Lup"); Switch = $true },
                @{ Name = "NoNewWindow"; Aliases = @("nnw"); Switch = $true },
                @{ Name = "PassThru"; Aliases = @(); Switch = $true },
                @{ Name = "RedirectStandardError"; Aliases = @("RSE") },
                @{ Name = "RedirectStandardInput"; Aliases = @("RSI") },
                @{ Name = "RedirectStandardOutput"; Aliases = @("RSO") },
                @{ Name = "UseNewEnvironment"; Aliases = @(); Switch = $true },
                @{ Name = "Verb"; Aliases = @() },
                @{ Name = "Wait"; Aliases = @(); Switch = $true },
                @{ Name = "WindowStyle"; Aliases = @() },
                @{ Name = "WorkingDirectory"; Aliases = @("WD") }
            ) + $common
        }
        "Get-Command" {
            return @(
                @{ Name = "All"; Aliases = @(); Switch = $true },
                @{ Name = "ArgumentList"; Aliases = @("Args") },
                @{ Name = "CommandType"; Aliases = @() },
                @{ Name = "FullyQualifiedModule"; Aliases = @("FQM") },
                @{ Name = "ListImported"; Aliases = @("li"); Switch = $true },
                @{ Name = "Module"; Aliases = @("PSSnapin") },
                # PowerShell 7.6. A module filter, not the command name.
                @{ Name = "ExcludeModule"; Aliases = @() },
                @{ Name = "Name"; Aliases = @() },
                @{ Name = "Noun"; Aliases = @() },
                @{ Name = "ParameterName"; Aliases = @() },
                @{ Name = "ParameterType"; Aliases = @() },
                @{ Name = "ShowCommandInfo"; Aliases = @(); Switch = $true },
                @{ Name = "Syntax"; Aliases = @(); Switch = $true },
                @{ Name = "TotalCount"; Aliases = @() },
                @{ Name = "Verb"; Aliases = @() },
                # PowerShell 7 parameters. Static analysis must honor them on 5.1 too.
                @{ Name = "UseAbbreviationExpansion"; Aliases = @(); Switch = $true },
                @{ Name = "UseFuzzyMatching"; Aliases = @(); Switch = $true },
                @{ Name = "FuzzyMinimumDistance"; Aliases = @() }
            ) + $common
        }
        default { return $null }
    }
}

function Get-CommandParameterChoices {
    param([string]$CommandName, [string]$Token)

    $catalog = @(Get-CommandParameterCatalog $CommandName)
    if ($catalog.Count -eq 0 -or [string]::IsNullOrEmpty($Token)) {
        return @()
    }

    # An exact name or alias wins over a prefix. -Verb is Verb, not Verbose.
    $exact = @()
    $prefix = @()
    foreach ($entry in $catalog) {
        $labels = @($entry.Name) + @($entry.Aliases)
        $matchedExact = $false
        foreach ($label in $labels) {
            if ($label.Equals($Token, [System.StringComparison]::OrdinalIgnoreCase)) {
                $exact += $entry
                $matchedExact = $true
                break
            }
        }
        if ($matchedExact) {
            continue
        }
        foreach ($label in $labels) {
            if ($label.StartsWith($Token, [System.StringComparison]::OrdinalIgnoreCase)) {
                $prefix += $entry
                break
            }
        }
    }

    # A declared parameter wins a prefix over common parameters.
    # -E is ExcludeModule, not ErrorAction or ErrorVariable.
    $declaredPrefix = @($prefix | Where-Object { -not ($_.ContainsKey("Common") -and $_.Common) })
    $chosen = if ($exact.Count -gt 0) {
        $exact
    } elseif ($declaredPrefix.Count -gt 0) {
        $declaredPrefix
    } else {
        $prefix
    }
    return @($chosen)
}

function Resolve-CommandParameter {
    param([string]$CommandName, [string]$Token)

    $chosen = @(Get-CommandParameterChoices $CommandName $Token)
    $names = @($chosen | ForEach-Object { $_.Name } | Select-Object -Unique)
    if ($names.Count -ne 1) {
        return $null
    }
    return @($chosen | Where-Object { $_.Name -eq $names[0] })[0]
}

function Test-AmbiguousNonSelectorValue {
    param([string]$CommandName, [string]$Token)

    # Several versions can share one abbreviation. When every match takes a
    # value and none of them names the tool, the next argument is a filter.
    $chosen = @(Get-CommandParameterChoices $CommandName $Token)
    $names = @($chosen | ForEach-Object { $_.Name } | Select-Object -Unique)
    if ($names.Count -lt 2) {
        return $false
    }
    foreach ($entry in $chosen) {
        if ($entry.ContainsKey("Switch") -and $entry.Switch) {
            return $false
        }
        if ($entry.Name -in @("FilePath", "Name")) {
            return $false
        }
    }
    return $true
}

function Resolve-SelectorParameter {
    param([string]$CommandName, [string]$Token)

    $entry = Resolve-CommandParameter $CommandName $Token
    return $null -ne $entry -and $entry.Name -in @("FilePath", "Name")
}

function Test-GetCommandCmdletSet {
    param([string]$CommandName, $Elements)

    if ($CommandName -ne "Get-Command") {
        return $false
    }

    foreach ($element in $Elements) {
        if ($element -isnot [System.Management.Automation.Language.CommandParameterAst]) {
            continue
        }
        $entry = Resolve-CommandParameter $CommandName $element.ParameterName
        if ($null -ne $entry -and $entry.Name -in @("Verb", "Noun")) {
            return $true
        }
    }
    return $false
}

function Test-SwitchParameter {
    param([string]$CommandName, [string]$Token)

    $entry = Resolve-CommandParameter $CommandName $Token
    return $null -ne $entry -and $entry.ContainsKey("Switch") -and $entry.Switch
}

function Test-FoldedSelectorNamesTestTool {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Value)

    # A directory named msbuild-tools is not the executable msbuild.exe.
    $leaf = ($Value.Trim() -replace '^.*[/\\]', '')
    return $leaf -match '(?i)^(dotnet(?:\.exe)?|vstest\.console(?:\.(?:exe|dll))?|vstest\.(?:exe|dll)|msbuild(?:\.exe)?)$'
}

function Test-SelectedConstantContains {
    param($Selected, $Expression)

    # Fold the argument itself. A lookup key inside it is not the executable.
    $value = Get-UnwrappedExpression $Selected
    if ($null -eq $value) {
        $value = $Selected
    }
    return $null -ne (Get-ConstantStringConcatenation $value) -and
        (Test-AstContainsNode $value $Expression)
}

function Test-InsideLargerConstantConcatenation {
    param($Expression)

    $node = $Expression.Parent
    while ($null -ne $node) {
        if ($node -is [System.Management.Automation.Language.BinaryExpressionAst] -and
            $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Plus -and
            $null -ne (Get-ConstantStringConcatenation $node)) {
            return $true
        }
        $node = $node.Parent
    }
    return $false
}

function Test-MentionsRawTestTool {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$CommandText)

    return (
        $CommandText -match "(?i)\bdotnet(?:\.exe)?\b" -or
        $CommandText -match "(?i)\bmsbuild(?:\.exe)?\b" -or
        $CommandText -match "(?i)\bvstest\.console(?:\.(?:exe|dll))?\b" -or
        $CommandText -match "(?i)\bvstest\.(?:exe|dll)\b" -or
        $CommandText -match "(?i)[/-](?:t|target):[^\r\n;&|]*\bVSTest\b")
}

function Resolve-LocalSchemaReference {
    param(
        [Parameter(Mandatory = $true)][string]$Reference,
        [Parameter(Mandatory = $true)][object]$RootSchema
    )

    if (-not $Reference.StartsWith("#/")) {
        throw "Only local proof-pool schema references are supported: $Reference"
    }

    $resolved = $RootSchema
    foreach ($encodedSegment in $Reference.Substring(2).Split("/")) {
        $segment = $encodedSegment.Replace("~1", "/").Replace("~0", "~")
        $property = Get-JsonProperty -Value $resolved -Name $segment
        if ($null -eq $property) {
            throw "Proof-pool schema reference does not resolve: $Reference"
        }
        $resolved = $property.Value
    }
    return [pscustomobject]@{ Value = $resolved }
}

function Test-JsonSchemaInteger {
    param([AllowNull()][AllowEmptyString()]$Value)

    $integerTypes = @(
        [System.Byte],
        [System.SByte],
        [System.Int16],
        [System.UInt16],
        [System.Int32],
        [System.UInt32],
        [System.Int64],
        [System.UInt64]
    )
    return $null -ne $Value -and $Value.GetType() -in $integerTypes
}

function Assert-SchemaKeywordValueShapes {
    param(
        [Parameter(Mandatory = $true)]$SchemaNode,
        [Parameter(Mandatory = $true)][string]$SchemaPath
    )

    foreach ($keyword in $SchemaNode.PSObject.Properties) {
        $value = $keyword.Value
        switch ($keyword.Name) {
            { $_ -in @('$ref', '$schema', '$id', 'title', 'description', 'pattern') } {
                if ($value -isnot [string]) {
                    throw ("Schema keyword '{0}' at {1} must be a string." -f
                        $keyword.Name, $SchemaPath)
                }
                if ($keyword.Name -ceq "pattern") {
                    try {
                        $null = New-Object System.Text.RegularExpressions.Regex $value
                    } catch {
                        throw "Schema keyword 'pattern' at $SchemaPath must be a valid regular expression."
                    }
                }
                break
            }
            "type" {
                if ($value -isnot [string] -or
                    $value -cnotin @("object", "array", "string", "integer", "boolean")) {
                    throw "Schema keyword 'type' at $SchemaPath must be a supported type string."
                }
                break
            }
            { $_ -in @("properties", "definitions") } {
                if ($value -isnot [System.Management.Automation.PSCustomObject]) {
                    throw ("Schema keyword '{0}' at {1} must be an object." -f
                        $keyword.Name, $SchemaPath)
                }
                break
            }
            "items" {
                if ($value -isnot [System.Management.Automation.PSCustomObject]) {
                    throw "Schema keyword 'items' at $SchemaPath must be an object."
                }
                break
            }
            "required" {
                if ($value -isnot [System.Array]) {
                    throw "Schema keyword 'required' at $SchemaPath must be an array of strings."
                }
                $requiredNames = New-Object 'System.Collections.Generic.HashSet[string]' (
                    [System.StringComparer]::Ordinal)
                foreach ($requiredName in @($value)) {
                    if ($requiredName -isnot [string] -or -not $requiredNames.Add($requiredName)) {
                        throw "Schema keyword 'required' at $SchemaPath must contain unique strings."
                    }
                }
                break
            }
            "enum" {
                if ($value -isnot [System.Array] -or @($value).Count -eq 0) {
                    throw "Schema keyword 'enum' at $SchemaPath must be a non-empty array."
                }
                $enumValues = New-Object 'System.Collections.Generic.HashSet[string]' (
                    [System.StringComparer]::Ordinal)
                foreach ($enumValue in @($value)) {
                    $serializedValue = ConvertTo-Json -InputObject $enumValue -Depth 100 -Compress
                    if (-not $enumValues.Add($serializedValue)) {
                        throw "Schema keyword 'enum' at $SchemaPath must contain unique values."
                    }
                }
                break
            }
            "uniqueItems" {
                if ($value -isnot [bool]) {
                    throw "Schema keyword 'uniqueItems' at $SchemaPath must be a Boolean."
                }
                break
            }
            { $_ -in @("minItems", "minLength") } {
                if (-not (Test-JsonSchemaInteger -Value $value) -or $value -lt 0) {
                    throw ("Schema keyword '{0}' at {1} must be a nonnegative integer." -f
                        $keyword.Name, $SchemaPath)
                }
                break
            }
            "additionalProperties" {
                if ($value -isnot [bool] -or $value) {
                    throw "Only additionalProperties=false is supported at $SchemaPath."
                }
                break
            }
        }
    }
}

function Assert-SupportedSchemaKeywords {
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$ValueSchema,
        [Parameter(Mandatory = $true)][object]$RootSchema,
        [Parameter(Mandatory = $true)][string]$SchemaPath
    )

    if ($ValueSchema -isnot [System.Management.Automation.PSCustomObject]) {
        throw "Schema node at $SchemaPath must be an object."
    }
    foreach ($schemaProperty in @($ValueSchema.PSObject.Properties)) {
        if ($schemaProperty.Name -cnotin $supportedSchemaKeywords) {
            throw "Unsupported proof-pool schema keyword '$($schemaProperty.Name)' at $SchemaPath."
        }
    }
    Assert-SchemaKeywordValueShapes -SchemaNode $ValueSchema -SchemaPath $SchemaPath

    $reference = Get-JsonProperty -Value $ValueSchema -Name '$ref'
    if ($null -ne $reference -and
        @($ValueSchema.PSObject.Properties).Count -ne 1) {
        throw "Schema `$ref at $SchemaPath cannot have sibling keywords under Draft-07."
    }
    if ($null -ne $reference) {
        $resolvedReferenceResult = Resolve-LocalSchemaReference `
            -Reference ([string]$reference.Value) `
            -RootSchema $RootSchema
        $resolvedReference = $resolvedReferenceResult.Value
        if ($resolvedReference -isnot [System.Management.Automation.PSCustomObject]) {
            throw "Schema `$ref target must resolve to a schema object at ${SchemaPath}: '$($reference.Value)'."
        }
    }
    $additionalProperties =
        Get-JsonProperty -Value $ValueSchema -Name "additionalProperties"
    if ($null -ne $additionalProperties -and
        ($additionalProperties.Value -isnot [bool] -or
            [bool]$additionalProperties.Value)) {
        throw "Only additionalProperties=false is supported at $SchemaPath."
    }
    $typeProperty = Get-JsonProperty -Value $ValueSchema -Name "type"
    $typeSpecificKeywords = @(
        @{ Type = "object"; Keywords = @("additionalProperties", "required", "properties") },
        @{ Type = "array"; Keywords = @("items", "minItems", "uniqueItems") },
        @{ Type = "string"; Keywords = @("minLength", "pattern") }
    )
    foreach ($requirement in $typeSpecificKeywords) {
        foreach ($keyword in $requirement.Keywords) {
            if ($null -eq (Get-JsonProperty -Value $ValueSchema -Name $keyword)) {
                continue
            }
            if ($null -eq $typeProperty -or
                [string]$typeProperty.Value -cne $requirement.Type) {
                throw "Schema keyword '$keyword' at $SchemaPath requires explicit type '$($requirement.Type)'."
            }
        }
    }

    foreach ($containerName in @("properties", "definitions")) {
        $container = Get-JsonProperty -Value $ValueSchema -Name $containerName
        if ($null -ne $container) {
            foreach ($child in @($container.Value.PSObject.Properties)) {
                Assert-SupportedSchemaKeywords `
                    -ValueSchema $child.Value `
                    -RootSchema $RootSchema `
                    -SchemaPath "$SchemaPath/$containerName/$($child.Name)"
            }
        }
    }

    $items = Get-JsonProperty -Value $ValueSchema -Name "items"
    if ($null -ne $items) {
        Assert-SupportedSchemaKeywords `
            -ValueSchema $items.Value `
            -RootSchema $RootSchema `
            -SchemaPath "$SchemaPath/items"
    }
}

function Assert-JsonSchemaValue {
    param(
        [AllowNull()][object]$Value,
        [Parameter(Mandatory = $true)][object]$ValueSchema,
        [Parameter(Mandatory = $true)][object]$RootSchema,
        [Parameter(Mandatory = $true)][string]$JsonPath
    )

    $reference = Get-JsonProperty -Value $ValueSchema -Name '$ref'
    if ($null -ne $reference) {
        $resolvedResult = Resolve-LocalSchemaReference `
            -Reference ([string]$reference.Value) `
            -RootSchema $RootSchema
        Assert-JsonSchemaValue `
            -Value $Value `
            -ValueSchema $resolvedResult.Value `
            -RootSchema $RootSchema `
            -JsonPath $JsonPath
        return
    }

    $constant = Get-JsonProperty -Value $ValueSchema -Name "const"
    if ($null -ne $constant -and -not (Compare-JsonValue $Value $constant.Value)) {
        throw "Proof-pool schema mismatch at ${JsonPath}: expected constant '$($constant.Value)'."
    }

    $enum = Get-JsonProperty -Value $ValueSchema -Name "enum"
    if ($null -ne $enum) {
        $enumMatch = $false
        foreach ($candidate in @($enum.Value)) {
            if (Compare-JsonValue $Value $candidate) {
                $enumMatch = $true
                break
            }
        }
        if (-not $enumMatch) {
            throw "Proof-pool schema mismatch at ${JsonPath}: value is not in the allowed set."
        }
    }

    $typeProperty = Get-JsonProperty -Value $ValueSchema -Name "type"
    if ($null -eq $typeProperty) {
        return
    }

    $schemaType = [string]$typeProperty.Value
    switch ($schemaType) {
        "object" {
            if ($null -eq $Value -or $Value -isnot [System.Management.Automation.PSCustomObject]) {
                throw "Proof-pool schema mismatch at ${JsonPath}: expected object."
            }

            $required = Get-JsonProperty -Value $ValueSchema -Name "required"
            if ($null -ne $required) {
                foreach ($requiredName in @($required.Value)) {
                    if ($null -eq (Get-JsonProperty -Value $Value -Name ([string]$requiredName))) {
                        throw "Proof-pool schema mismatch at ${JsonPath}: missing '$requiredName'."
                    }
                }
            }

            $properties = Get-JsonProperty -Value $ValueSchema -Name "properties"
            $additional = Get-JsonProperty -Value $ValueSchema -Name "additionalProperties"
            foreach ($property in @($Value.PSObject.Properties)) {
                $propertySchema = if ($null -eq $properties) {
                    $null
                } else {
                    Get-JsonProperty -Value $properties.Value -Name $property.Name
                }
                if ($null -eq $propertySchema) {
                    if ($null -ne $additional -and $additional.Value -eq $false) {
                        throw "Proof-pool schema mismatch at ${JsonPath}: unexpected '$($property.Name)'."
                    }
                    continue
                }
                Assert-JsonSchemaValue `
                    -Value $property.Value `
                    -ValueSchema $propertySchema.Value `
                    -RootSchema $RootSchema `
                    -JsonPath "$JsonPath/$($property.Name)"
            }
        }
        "array" {
            if ($Value -isnot [System.Array]) {
                throw "Proof-pool schema mismatch at ${JsonPath}: expected array."
            }

            $values = @($Value)
            $minimumItems = Get-JsonProperty -Value $ValueSchema -Name "minItems"
            if ($null -ne $minimumItems -and $values.Count -lt [int]$minimumItems.Value) {
                throw "Proof-pool schema mismatch at ${JsonPath}: too few items."
            }

            $uniqueItems = Get-JsonProperty -Value $ValueSchema -Name "uniqueItems"
            if ($null -ne $uniqueItems -and $uniqueItems.Value -eq $true) {
                $seen = New-Object 'System.Collections.Generic.HashSet[string]' (
                    [System.StringComparer]::Ordinal)
                foreach ($item in $values) {
                    $key = ConvertTo-Json -InputObject $item -Depth 100 -Compress
                    if (-not $seen.Add($key)) {
                        throw "Proof-pool schema mismatch at ${JsonPath}: duplicate array item."
                    }
                }
            }

            $items = Get-JsonProperty -Value $ValueSchema -Name "items"
            if ($null -ne $items) {
                for ($index = 0; $index -lt $values.Count; $index++) {
                    Assert-JsonSchemaValue `
                        -Value $values[$index] `
                        -ValueSchema $items.Value `
                        -RootSchema $RootSchema `
                        -JsonPath "$JsonPath/$index"
                }
            }
        }
        "string" {
            if ($Value -isnot [string]) {
                throw "Proof-pool schema mismatch at ${JsonPath}: expected string."
            }

            $minimumLength = Get-JsonProperty -Value $ValueSchema -Name "minLength"
            if ($null -ne $minimumLength -and $Value.Length -lt [int]$minimumLength.Value) {
                throw "Proof-pool schema mismatch at ${JsonPath}: string is too short."
            }

            $pattern = Get-JsonProperty -Value $ValueSchema -Name "pattern"
            if ($null -ne $pattern -and $Value -cnotmatch [string]$pattern.Value) {
                throw "Proof-pool schema mismatch at ${JsonPath}: string does not match its pattern."
            }
        }
        "integer" {
            $integerTypes = @(
                [System.Byte],
                [System.SByte],
                [System.Int16],
                [System.UInt16],
                [System.Int32],
                [System.UInt32],
                [System.Int64],
                [System.UInt64]
            )
            if ($null -eq $Value -or $Value.GetType() -notin $integerTypes) {
                throw "Proof-pool schema mismatch at ${JsonPath}: expected integer."
            }
        }
        "boolean" {
            if ($Value -isnot [bool]) {
                throw "Proof-pool schema mismatch at ${JsonPath}: expected boolean."
            }
        }
        default {
            throw "Unsupported proof-pool schema type '$schemaType' at $JsonPath."
        }
    }
}

$schemaText = [System.IO.File]::ReadAllText($SchemaPath)
$inventoryText = [System.IO.File]::ReadAllText($InventoryPath)
if ($schemaText.Contains([string][char]0x2014) -or $inventoryText.Contains([string][char]0x2014)) {
    throw "Proof-pool schema and inventory must not contain em dashes."
}

try {
    $schema = $schemaText | ConvertFrom-Json
    $inventory = $inventoryText | ConvertFrom-Json
} catch {
    throw "Proof-pool JSON could not be parsed: $($_.Exception.Message)"
}

Assert-SupportedSchemaKeywords -ValueSchema $schema -RootSchema $schema -SchemaPath '$'
if ($schema.'$schema' -ne "http://json-schema.org/draft-07/schema#" -or
    $schema.type -ne "object" -or
    $null -eq $schema.definitions) {
    throw "Proof-pool schema must be a draft-07 object schema with definitions."
}

if (-not $ForceFallback -and $testJson -and $testJson.Parameters.ContainsKey("SchemaFile")) {
    $schemaErrors = @()
    $schemaValid = $inventoryText | Test-Json `
        -SchemaFile $SchemaPath `
        -ErrorAction SilentlyContinue `
        -ErrorVariable schemaErrors
    if (-not $schemaValid) {
        # Some Test-Json versions return false without capturable error details.
        # Preserve the repository's precise diagnostic; never admit a rejected input.
        Assert-JsonSchemaValue `
            -Value $inventory `
            -ValueSchema $schema `
            -RootSchema $schema `
            -JsonPath '$'
        $details = ($schemaErrors | ForEach-Object { $_.Exception.Message }) -join [Environment]::NewLine
        throw "Proof-pool inventory does not match its schema.$([Environment]::NewLine)$details"
    }
} else {
    Assert-JsonSchemaValue `
        -Value $inventory `
        -ValueSchema $schema `
        -RootSchema $schema `
        -JsonPath '$'
}

$poolIds = @($inventory.pools | ForEach-Object { $_.id })
$duplicatePoolIds = @($poolIds | Group-Object | Where-Object Count -gt 1 | ForEach-Object Name)
if ($duplicatePoolIds.Count -gt 0) {
    throw "Proof-pool IDs must be unique: $($duplicatePoolIds -join ', ')"
}

foreach ($pool in $inventory.pools) {
    $commandIds = @($pool.authoritativeCommands | ForEach-Object { $_.id })
    $duplicateCommandIds = @(
        $commandIds | Group-Object | Where-Object Count -gt 1 | ForEach-Object Name
    )
    if ($duplicateCommandIds.Count -gt 0) {
        throw "Proof pool '$($pool.id)' has duplicate command IDs: $($duplicateCommandIds -join ', ')"
    }

    foreach ($command in $pool.authoritativeCommands) {
        $commandText = [string]$command.command
        $normalizedCommand = $commandText -replace '[''"]', ''
        $proofTestPattern = "^(?:\`$env:OPENCLAW_RUN_E2E = '1'; (?:\`$env:OPENCLAW_RUN_OLLAMA_E2E = '1'; )?)?\.\\scripts\\run-proof-tests\.ps1 -Project '(?<project>[^']+)' -Filter '[^']+' -ResultName '[a-z0-9]+(?:-[a-z0-9]+)*'(?: -RuntimeIdentifier (?:win-x64|win-arm64))?$"
        $commandPathProperty = Get-JsonProperty -Value $command -Name "path"
        $commandPath = if ($null -eq $commandPathProperty) {
            ""
        } else {
            [string]$commandPathProperty.Value
        }
        $invokesProofRunner =
            $commandPath -ieq "scripts\run-proof-tests.ps1" -or
            $normalizedCommand -match "(?i)\brun-proof-tests\.ps1\b"
        $mentionsRawTestTool = Test-MentionsRawTestTool $normalizedCommand
        if (-not $mentionsRawTestTool -and $commandText.Contains('+')) {
            # Only a parsed string concatenation can hide a tool name. A plus sign
            # inside one quoted path, including apostrophes around it, is literal text.
            $tokens = $null
            $parseErrors = $null
            $commandAst = [System.Management.Automation.Language.Parser]::ParseInput(
                $commandText,
                [ref]$tokens,
                [ref]$parseErrors)
            # A newer-syntax error must not hide another expression that did parse.
            foreach ($binary in @($commandAst.FindAll({
                param($node)
                $node -is [System.Management.Automation.Language.BinaryExpressionAst] -and
                $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Plus
            }, $true))) {
                # Grouping parentheses sit between nested plus nodes. Skip a piece
                # when a larger constant concatenation contains it.
                if (Test-InsideLargerConstantConcatenation $binary) {
                    continue
                }
                # A path or message argument is not a command, even when the
                # finished text contains a tool name.
                if (-not (Test-ConcatenationNamesCommand $binary)) {
                    continue
                }
                $joined = Get-ConstantStringConcatenation $binary
                if ($null -ne $joined -and (Test-FoldedSelectorNamesTestTool $joined)) {
                    $mentionsRawTestTool = $true
                    break
                }
            }
        }
        if ($command.kind -eq "proof-test" -or $invokesProofRunner) {
            if ($command.kind -ne "proof-test") {
                throw "Proof runner command '$($pool.id)/$($command.id)' must use kind 'proof-test'."
            }
            $proofTestMatch = [regex]::Match(
                [string]$command.command,
                $proofTestPattern,
                [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
            if ($commandPath -cne "scripts\run-proof-tests.ps1" -or
                -not $proofTestMatch.Success) {
                throw "Proof test command '$($pool.id)/$($command.id)' must use the restricted scripts\run-proof-tests.ps1 contract."
            }
            [void](Resolve-RepositoryFile `
                -RelativePath $proofTestMatch.Groups["project"].Value `
                -Context "Proof test project for '$($pool.id)/$($command.id)'")
        } elseif ($command.kind -eq "repository" -and
            -not [string]::IsNullOrWhiteSpace($commandPath)) {
            $expectedRepositoryPath = ".\" + $commandPath
            $isDirectScriptCommand =
                $commandPath.EndsWith(".ps1", [System.StringComparison]::OrdinalIgnoreCase) -and
                (Test-DirectRepositoryScriptCommand `
                    -CommandText ([string]$command.command) `
                    -ExpectedPath $expectedRepositoryPath)
            $isSafeProjectBuild =
                $commandPath.EndsWith(".csproj", [System.StringComparison]::OrdinalIgnoreCase) -and
                (Test-SafeRepositoryProjectBuildCommand `
                    -CommandText ([string]$command.command) `
                    -ExpectedPath $expectedRepositoryPath)
            if ($mentionsRawTestTool -and -not $isSafeProjectBuild) {
                throw "Command '$($pool.id)/$($command.id)' must use kind 'proof-test' instead of invoking dotnet directly."
            }
            if (-not $isDirectScriptCommand -and -not $isSafeProjectBuild) {
                throw "Repository command '$($pool.id)/$($command.id)' must directly invoke its declared script or use the restricted project build contract."
            }
        } elseif ($mentionsRawTestTool) {
            throw "Command '$($pool.id)/$($command.id)' must use kind 'proof-test' instead of invoking dotnet directly."
        }
        if ($command.kind -in @("repository", "proof-test") -and
            -not $command.PSObject.Properties.Name.Contains("path")) {
            throw "Repository-backed command '$($pool.id)/$($command.id)' must declare path."
        }
        if ($command.PSObject.Properties.Name.Contains("path") -and
            $command.kind -notin @("repository", "proof-test")) {
            throw "Command '$($pool.id)/$($command.id)' may declare path only for repository or proof-test kinds."
        }
        if ($command.PSObject.Properties.Name.Contains("path")) {
            [void](Resolve-RepositoryFile `
                -RelativePath ([string]$command.path) `
                -Context "Proof-pool entry point for '$($pool.id)/$($command.id)'")
        }
    }
}

$templatePath = Join-Path $repoRootPath ".github\pull_request_template.md"
$expectedHeading = "## $($inventory.declaration.prBodySection)"
$templateHeadings = @(
    [System.IO.File]::ReadAllLines($templatePath) |
        Where-Object { $_ -ceq $expectedHeading }
)
if ($templateHeadings.Count -ne 1) {
    throw "PR template must contain exactly one declaration heading: $expectedHeading"
}

$proofPoolDocsPath = Join-Path $repoRootPath "docs\PROOF_POOLS.md"
$documentedPoolIds = @(
    [System.IO.File]::ReadAllLines($proofPoolDocsPath) |
        ForEach-Object {
            $match = [regex]::Match($_, '^\|\s*`(?<id>[a-z0-9]+(?:-[a-z0-9]+)*)`\s*\|')
            if ($match.Success) {
                $match.Groups["id"].Value
            }
        }
)
$duplicateDocumentedIds = @(
    $documentedPoolIds |
        Group-Object |
        Where-Object Count -gt 1 |
        ForEach-Object Name
)
if ($duplicateDocumentedIds.Count -gt 0) {
    throw "Proof-pool documentation contains duplicate IDs: $($duplicateDocumentedIds -join ', ')"
}

$poolIdSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::Ordinal)
foreach ($poolId in $poolIds) {
    [void]$poolIdSet.Add($poolId)
}
$documentedPoolIdSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::Ordinal)
foreach ($documentedPoolId in $documentedPoolIds) {
    [void]$documentedPoolIdSet.Add($documentedPoolId)
}
$missingDocumentedIds = @($poolIds | Where-Object { -not $documentedPoolIdSet.Contains($_) })
$unknownDocumentedIds = @($documentedPoolIds | Where-Object { -not $poolIdSet.Contains($_) })
if ($missingDocumentedIds.Count -gt 0 -or $unknownDocumentedIds.Count -gt 0) {
    throw "Proof-pool documentation ID drift. Missing: $($missingDocumentedIds -join ', '); unknown: $($unknownDocumentedIds -join ', ')."
}

Write-Host "Proof-pool validation passed: $($inventory.pools.Count) named pools checked." -ForegroundColor Green
