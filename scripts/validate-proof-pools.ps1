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
        if (Test-InvokedGetCommandName $command $Expression) {
            return $true
        }
        return Test-WrapperSelectorContains $literalName $elements $Expression
    }

    if (Test-InvokedGetCommandName $command $Expression) {
        return $true
    }
    return Test-WrapperSelectorContains $command.GetCommandName() $elements $Expression
}

function Test-CallOperatorInvokes {
    param($CommandAst)

    # & ((Get-Command ...)) is still a call. Grouping parentheses are transparent.
    # A pipeline with more than one command is discovery, not invocation.
    $node = $CommandAst.Parent
    while ($null -ne $node) {
        if ($node -is [System.Management.Automation.Language.PipelineAst]) {
            if (@($node.PipelineElements).Count -ne 1) {
                return $false
            }
            $node = $node.Parent
            continue
        }
        if ($node -is [System.Management.Automation.Language.ParenExpressionAst] -or
            $node -is [System.Management.Automation.Language.CommandExpressionAst]) {
            $node = $node.Parent
            continue
        }
        if ($node -is [System.Management.Automation.Language.CommandAst]) {
            $operator = $node.InvocationOperator
            if ($operator -ne [System.Management.Automation.Language.TokenKind]::Ampersand -and
                $operator -ne [System.Management.Automation.Language.TokenKind]::Dot) {
                return $false
            }
            $callElements = @($node.CommandElements)
            return $callElements.Count -gt 0 -and (Test-AstContainsNode $callElements[0] $CommandAst)
        }
        return $false
    }
    return $false
}

function Test-InvokedGetCommandName {
    param($CommandAst, $Expression)

    # & (Get-Command ('do' + 'tnet') -CommandType Application -ErrorAction Stop)
    # still invokes that positional name. -Type is the same filter.
    # -ErrorAction does not replace it. A splat can supply Name, so a
    # positional path beside a splat is not the command.
    if ($CommandAst.GetCommandName() -ne "Get-Command") {
        return $false
    }
    if (-not (Test-CallOperatorInvokes $CommandAst)) {
        return $false
    }

    $elements = @($CommandAst.CommandElements)
    $namedArgument = $null
    $sawName = $false
    $positional = $null
    $blockPositional = $false
    for ($index = 1; $index -lt $elements.Count; $index++) {
        $element = $elements[$index]
        if ($element -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $element.Splatted) {
            $blockPositional = $true
            continue
        }
        if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
            $isSwitch = $element.ParameterName.Equals("Verbose", [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("vb", [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("Debug", [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("db", [System.StringComparison]::OrdinalIgnoreCase)
            if ($isSwitch) {
                continue
            }
            $isName = $element.ParameterName.Equals("Name", [System.StringComparison]::OrdinalIgnoreCase)
            $argument = $element.Argument
            $hasSeparateArgument = $null -eq $argument -and
                ($index + 1) -lt $elements.Count -and
                $elements[$index + 1] -isnot [System.Management.Automation.Language.CommandParameterAst] -and
                -not ($elements[$index + 1] -is [System.Management.Automation.Language.VariableExpressionAst] -and
                    $elements[$index + 1].Splatted)
            if ($hasSeparateArgument) {
                $argument = $elements[$index + 1]
                $index++
            }
            $isApplicationFilter = $element.ParameterName.Equals(
                    "CommandType",
                    [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("Type", [System.StringComparison]::OrdinalIgnoreCase)
            $isErrorAction = $element.ParameterName.Equals(
                    "ErrorAction",
                    [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("EA", [System.StringComparison]::OrdinalIgnoreCase)
            # -ErrorVariable names the variable that stores the error record.
            # The positional command name stays the selected executable.
            $isErrorVariable = $element.ParameterName.Equals(
                    "ErrorVariable",
                    [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("ev", [System.StringComparison]::OrdinalIgnoreCase)
            # -WarningAction stores an action preference. It does not select the command.
            $isWarningAction = $element.ParameterName.Equals(
                    "WarningAction",
                    [System.StringComparison]::OrdinalIgnoreCase) -or
                $element.ParameterName.Equals("wa", [System.StringComparison]::OrdinalIgnoreCase)
            if ($isName) {
                $namedArgument = $argument
                $sawName = $true
            } elseif (-not $isApplicationFilter -and -not $isErrorAction -and
                -not $isErrorVariable -and -not $isWarningAction) {
                $blockPositional = $true
            }
            continue
        }
        if ($null -eq $positional) {
            $positional = $element
        }
    }
    if ($sawName) {
        return $null -ne $namedArgument -and (Test-SelectedConstantContains $namedArgument $Expression)
    }
    if ($blockPositional) {
        return $false
    }
    return $null -ne $positional -and (Test-SelectedConstantContains $positional $Expression)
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

function Get-WrapperParameterRole {
    param($Element)

    # -Pa matches both Path and PassThru, so it stays ambiguous.
    # An unmatched name, including -UseNewEnvironment, does not take the next path.
    $written = $Element.ParameterName
    $selectors = @("FilePath", "PSPath", "Path", "FileP")
    $switches = @(
        "Wait", "NoNewWindow", "nnw", "Verbose", "vb", "Debug", "db",
        "WhatIf", "wi", "Confirm", "cf", "PassThru")
    $values = @(
        "ArgumentList", "Args", "ProgressAction", "WorkingDirectory", "WD",
        "RedirectStandardOutput", "RSO", "RedirectStandardError", "RSE",
        "RedirectStandardInput", "RSI", "ErrorVariable", "ev",
        "WarningVariable", "wv", "OutVariable", "ov",
        "InformationVariable", "iv",
        "ErrorAction", "ea", "WindowStyle", "Environment")
    $selectorHits = @($selectors | Where-Object {
        $_.StartsWith($written, [System.StringComparison]::OrdinalIgnoreCase)
    })
    $switchHits = @($switches | Where-Object {
        $_.StartsWith($written, [System.StringComparison]::OrdinalIgnoreCase)
    })
    $valueHits = @($values | Where-Object {
        $_.StartsWith($written, [System.StringComparison]::OrdinalIgnoreCase)
    })
    if ($selectorHits.Count -gt 0 -and $switchHits.Count -eq 0 -and $valueHits.Count -eq 0) {
        return "Selector"
    }
    if ($switchHits.Count -gt 0 -and $selectorHits.Count -eq 0 -and $valueHits.Count -eq 0) {
        return "Switch"
    }
    if ($valueHits.Count -gt 0 -and $selectorHits.Count -eq 0 -and $switchHits.Count -eq 0) {
        return "Value"
    }
    if ($selectorHits.Count -eq 0 -and $switchHits.Count -eq 0 -and $valueHits.Count -eq 0) {
        return "Unknown"
    }
    return "Ambiguous"
}

function Test-WrapperSelectorContains {
    param($CommandName, $Elements, $Expression)

    # FilePath, its PSPath and Path aliases, and the positional value after
    # -Environment select the executable. A log passed to -ArgumentList does not.
    if ($CommandName -notin @("Start-Process", "start", "saps")) {
        return $false
    }

    $selectorArgument = $null
    $sawSelector = $false
    $positional = $null
    for ($index = 1; $index -lt $Elements.Count; $index++) {
        $element = $Elements[$index]
        if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
            $role = Get-WrapperParameterRole $element
            $argument = $element.Argument
            $hasSeparateArgument = $null -eq $argument -and
                ($index + 1) -lt $Elements.Count -and
                $Elements[$index + 1] -isnot [System.Management.Automation.Language.CommandParameterAst]
            if (($role -eq "Selector" -or $role -eq "Value") -and
                $hasSeparateArgument) {
                $argument = $Elements[$index + 1]
                $index++
            }
            if ($role -eq "Selector") {
                $selectorArgument = $argument
                $sawSelector = $true
            }
            continue
        }
        # A splat is not a positional argument. Its executable is resolved once.
        if ($element -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $element.Splatted) {
            continue
        }
        if ($null -eq $positional) {
            $positional = $element
        }
    }

    if ($sawSelector) {
        return $null -ne $selectorArgument -and (Test-SelectedConstantContains $selectorArgument $Expression)
    }
    # A branch that can still assign FilePath leaves the executable unknown.
    # The following path is an argument when that assignment runs.
    if (Test-SplattedFilePathIsUnresolved $Elements[0].Parent) {
        return $false
    }
    $splatExecutable = Get-SplatExecutableExpression $Elements[0].Parent
    if ($null -ne $splatExecutable) {
        return Test-SelectedConstantContains $splatExecutable $Expression
    }
    # A splat whose value is not a hashtable or array does not establish
    # FilePath. The following document path is not the executable.
    if (Test-CommandHasUnestablishedSplat $Elements[0].Parent) {
        return $false
    }
    return $null -ne $positional -and (Test-SelectedConstantContains $positional $Expression)
}

function Test-ExtentContainsCommand {
    param($Extent, $CommandAst)

    if ($null -eq $Extent) {
        return $false
    }
    return $CommandAst.Extent.StartOffset -ge $Extent.StartOffset -and
        $CommandAst.Extent.EndOffset -le $Extent.EndOffset
}

function Test-ConstantComparisonValue {
    param($Node)

    # A comparison with a variable is not established.
    if ($Node -isnot [System.Management.Automation.Language.BinaryExpressionAst]) {
        return $null
    }
    $operator = $Node.Operator
    $supported = @(
        [System.Management.Automation.Language.TokenKind]::Ieq,
        [System.Management.Automation.Language.TokenKind]::Ine,
        [System.Management.Automation.Language.TokenKind]::Ilt,
        [System.Management.Automation.Language.TokenKind]::Igt)
    if ($operator -notin $supported) {
        return $null
    }
    $leftNode = Get-UnwrappedExpression $Node.Left
    $rightNode = Get-UnwrappedExpression $Node.Right
    $leftIsConstant = $leftNode -is [System.Management.Automation.Language.ConstantExpressionAst] -or
        $leftNode -is [System.Management.Automation.Language.StringConstantExpressionAst]
    $rightIsConstant = $rightNode -is [System.Management.Automation.Language.ConstantExpressionAst] -or
        $rightNode -is [System.Management.Automation.Language.StringConstantExpressionAst]
    if (-not $leftIsConstant -or -not $rightIsConstant) {
        return $null
    }
    $left = $leftNode.Value
    $right = $rightNode.Value
    if ($operator -eq [System.Management.Automation.Language.TokenKind]::Ine) {
        return ($left -ne $right)
    }
    if ($operator -eq [System.Management.Automation.Language.TokenKind]::Ilt) {
        return ($left -lt $right)
    }
    if ($operator -eq [System.Management.Automation.Language.TokenKind]::Igt) {
        return ($left -gt $right)
    }
    return ($left -eq $right)
}

function Get-ConstantConditionValue {
    param($Condition)

    # $true, $false, and a comparison of two constants are established.
    # 1 -eq 2 does not run. A variable comparison is not established.
    $node = $Condition
    if ($node -is [System.Management.Automation.Language.PipelineAst]) {
        $parts = @($node.PipelineElements)
        if ($parts.Count -ne 1 -or
            $parts[0] -isnot [System.Management.Automation.Language.CommandExpressionAst]) {
            return $null
        }
        $node = $parts[0].Expression
    }
    $node = Get-UnwrappedExpression $node
    if ($node -is [System.Management.Automation.Language.VariableExpressionAst]) {
        if ($node.VariablePath.UserPath.Equals("true", [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
        if ($node.VariablePath.UserPath.Equals("false", [System.StringComparison]::OrdinalIgnoreCase)) {
            return $false
        }
        return $null
    }
    return Test-ConstantComparisonValue $node
}

function Get-StatementsBeforeCommand {
    param($Statements, $CommandAst, $BeforeOffset)

    # A constant $true body before the command is in scope. A constant
    # $false body is not, and neither is a function body.
    if ($null -eq $BeforeOffset) {
        $BeforeOffset = $CommandAst.Extent.StartOffset
    }
    $found = @()
    foreach ($statement in @($Statements)) {
        if ($null -eq $statement -or $statement.Extent.StartOffset -ge $BeforeOffset) {
            continue
        }
        $found += $statement
        if ($statement -is [System.Management.Automation.Language.IfStatementAst]) {
            $launchBody = $null
            foreach ($clause in @($statement.Clauses)) {
                $body = $clause.Item2
                if ($null -ne $body -and (Test-ExtentContainsCommand $body.Extent $CommandAst)) {
                    $launchBody = $body
                    break
                }
            }
            if ($null -eq $launchBody -and $null -ne $statement.ElseClause -and
                (Test-ExtentContainsCommand $statement.ElseClause.Extent $CommandAst)) {
                $launchBody = $statement.ElseClause
            }
            if ($null -ne $launchBody) {
                # A sibling arm cannot change the splat seen by this launch.
                $found += @(Get-StatementsBeforeCommand $launchBody.Statements $CommandAst $BeforeOffset)
                continue
            }
            $allConstantFalse = $true
            $blockedByUnknown = $false
            foreach ($clause in @($statement.Clauses)) {
                if ($blockedByUnknown) {
                    # elseif runs only after the earlier conditions are false.
                    $allConstantFalse = $false
                    continue
                }
                $conditionValue = Get-ConstantConditionValue $clause.Item1
                if ($conditionValue -eq $false) {
                    continue
                }
                if ($conditionValue -ne $true) {
                    $blockedByUnknown = $true
                    $allConstantFalse = $false
                    continue
                }
                $allConstantFalse = $false
                $body = $clause.Item2
                if ($null -ne $body) {
                    $found += @(Get-StatementsBeforeCommand $body.Statements $CommandAst $BeforeOffset)
                }
                break
            }
            if ($allConstantFalse -and $null -ne $statement.ElseClause) {
                $found += @(Get-StatementsBeforeCommand $statement.ElseClause.Statements $CommandAst $BeforeOffset)
            }
        }
    }
    return $found
}

function Test-KeySelectsFilePath {
    param($KeyAst)

    $node = Expand-StaticExpression $KeyAst
    if ($node -is [System.Management.Automation.Language.PipelineAst]) {
        $parts = @($node.PipelineElements)
        if ($parts.Count -eq 1 -and
            $parts[0] -is [System.Management.Automation.Language.CommandExpressionAst]) {
            $node = Expand-StaticExpression $parts[0].Expression
        }
    }
    if ($node -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) {
        return $false
    }
    foreach ($selector in @("FilePath", "PSPath", "Path", "FileP")) {
        if ($node.Value.Equals($selector, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Test-AssignmentWritesFilePath {
    param($Statement, [string]$VariableName)

    if ($Statement -isnot [System.Management.Automation.Language.AssignmentStatementAst]) {
        return $false
    }
    $target = $null
    $selectsFilePath = $false
    if ($Statement.Left -is [System.Management.Automation.Language.IndexExpressionAst]) {
        $target = $Statement.Left.Target
        $selectsFilePath = Test-KeySelectsFilePath $Statement.Left.Index
    } elseif ($Statement.Left -is [System.Management.Automation.Language.MemberExpressionAst]) {
        $target = $Statement.Left.Expression
        $selectsFilePath = Test-KeySelectsFilePath $Statement.Left.Member
    }
    return $selectsFilePath -and
        $target -is [System.Management.Automation.Language.VariableExpressionAst] -and
        $target.VariablePath.UserPath.Equals(
            $VariableName,
            [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-HashtableFilePathExpression {
    param($Right)

    # (@{FilePath='notepad.exe'}) is still the hashtable. Parentheses do not
    # change which argument binds to FilePath.
    $Right = Expand-StaticExpression $Right
    if ($Right -isnot [System.Management.Automation.Language.HashtableAst]) {
        return $null
    }
    foreach ($pair in @($Right.KeyValuePairs)) {
        $key = $pair.Item1
        if ($key -isnot [System.Management.Automation.Language.StringConstantExpressionAst]) {
            continue
        }
        foreach ($selector in @("FilePath", "PSPath", "Path", "FileP")) {
            if ($key.Value.Equals($selector, [System.StringComparison]::OrdinalIgnoreCase)) {
                $value = $pair.Item2
                if ($value -is [System.Management.Automation.Language.PipelineAst]) {
                    $parts = @($value.PipelineElements)
                    if ($parts.Count -eq 1 -and
                        $parts[0] -is [System.Management.Automation.Language.CommandExpressionAst]) {
                        $value = $parts[0].Expression
                    }
                }
                return Expand-StaticExpression $value
            }
        }
    }
    return $null
}

function Test-AssignmentSuppliesBoundFilePath {
    param($Statement, $Holders)

    if ($Statement -isnot [System.Management.Automation.Language.AssignmentStatementAst]) {
        return $false
    }
    foreach ($holder in @($Holders)) {
        if ($Statement.Extent.StartOffset -le $holder.Offset) {
            continue
        }
        if (Test-AssignmentWritesFilePath $Statement $holder.Name) {
            return $true
        }
        $left = $Statement.Left
        if ($left -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $left.VariablePath.UserPath.Equals(
                $holder.Name,
                [System.StringComparison]::OrdinalIgnoreCase) -and
            $null -ne (Get-HashtableFilePathExpression $Statement.Right)) {
            return $true
        }
    }
    return $false
}

function Test-StatementsSupplyBoundFilePath {
    param($Statements, $Holders)

    foreach ($statement in @($Statements)) {
        if (Test-AssignmentSuppliesBoundFilePath $statement $Holders) {
            return $true
        }
        if ($statement -isnot [System.Management.Automation.Language.IfStatementAst]) {
            continue
        }
        foreach ($clause in @($statement.Clauses)) {
            $conditionValue = Get-ConstantConditionValue $clause.Item1
            if ($conditionValue -eq $false) {
                continue
            }
            $body = $clause.Item2
            if ($null -ne $body -and
                (Test-StatementsSupplyBoundFilePath $body.Statements $Holders)) {
                return $true
            }
            if ($conditionValue -eq $true) {
                break
            }
        }
    }
    return $false
}

function Test-UnknownBranchSuppliesFilePath {
    param($CommandAst, $Holders, [int]$LatestWriteOffset)

    # A constant true arm is already in scope. A constant false arm is not.
    # Any other arm can still write FilePath, so the executable is unknown.
    $node = $CommandAst
    while ($null -ne $node) {
        while ($null -ne $node -and
            $node -isnot [System.Management.Automation.Language.NamedBlockAst] -and
            $node -isnot [System.Management.Automation.Language.StatementBlockAst]) {
            $node = $node.Parent
        }
        if ($null -eq $node) {
            return $false
        }
        foreach ($statement in @(Get-StatementsBeforeCommand $node.Statements $CommandAst)) {
            if ($statement -isnot [System.Management.Automation.Language.IfStatementAst]) {
                continue
            }
            if ($statement.Extent.EndOffset -le $LatestWriteOffset) {
                continue
            }
            $containsCommand = $false
            foreach ($clause in @($statement.Clauses)) {
                $body = $clause.Item2
                if ($null -ne $body -and (Test-ExtentContainsCommand $body.Extent $CommandAst)) {
                    $containsCommand = $true
                    break
                }
            }
            if (-not $containsCommand -and $null -ne $statement.ElseClause -and
                (Test-ExtentContainsCommand $statement.ElseClause.Extent $CommandAst)) {
                $containsCommand = $true
            }
            if ($containsCommand) {
                continue
            }
            $blockedByUnknown = $false
            foreach ($clause in @($statement.Clauses)) {
                if ($blockedByUnknown) {
                    continue
                }
                $conditionValue = Get-ConstantConditionValue $clause.Item1
                if ($conditionValue -eq $false) {
                    continue
                }
                if ($conditionValue -eq $true) {
                    break
                }
                $blockedByUnknown = $true
                $body = $clause.Item2
                if ($null -ne $body -and
                    (Test-StatementsSupplyBoundFilePath $body.Statements $Holders)) {
                    return $true
                }
            }
            if ($blockedByUnknown -and $null -ne $statement.ElseClause -and
                (Test-StatementsSupplyBoundFilePath $statement.ElseClause.Statements $Holders)) {
                return $true
            }
        }
        $node = $node.Parent
    }
    return $false
}

function Test-SplattedFilePathIsUnresolved {
    param($CommandAst)

    if ($null -eq $CommandAst) {
        return $false
    }
    foreach ($element in @($CommandAst.CommandElements)) {
        if ($element -isnot [System.Management.Automation.Language.VariableExpressionAst] -or
            -not $element.Splatted) {
            continue
        }
        $binding = Resolve-AssignedExpression $CommandAst $element.VariablePath.UserPath
        if ($null -eq $binding) {
            continue
        }
        $latest = -1
        foreach ($holder in @($binding.Holders)) {
            $write = Get-LatestFilePathWriteValue $CommandAst $holder.Name $holder.Offset
            if ($null -ne $write -and $write.Offset -gt $latest) {
                $latest = $write.Offset
            }
        }
        if (Test-UnknownBranchSuppliesFilePath $CommandAst $binding.Holders $latest) {
            return $true
        }
    }
    return $false
}

function Get-LatestFilePathWriteValue {
    param($CommandAst, [string]$VariableName, $AfterOffset)

    $node = $CommandAst
    while ($null -ne $node) {
        while ($null -ne $node -and
            $node -isnot [System.Management.Automation.Language.NamedBlockAst] -and
            $node -isnot [System.Management.Automation.Language.StatementBlockAst]) {
            $node = $node.Parent
        }
        if ($null -eq $node) {
            return $null
        }
        $statements = @(Get-StatementsBeforeCommand $node.Statements $CommandAst)
        $reassignAt = $null
        foreach ($statement in $statements) {
            if ($statement -isnot [System.Management.Automation.Language.AssignmentStatementAst] -or
                $statement.Extent.StartOffset -le $AfterOffset) {
                continue
            }
            $left = $statement.Left
            if ($left -is [System.Management.Automation.Language.VariableExpressionAst] -and
                $left.VariablePath.UserPath.Equals(
                    $VariableName,
                    [System.StringComparison]::OrdinalIgnoreCase) -and
                ($null -eq $reassignAt -or $statement.Extent.StartOffset -lt $reassignAt)) {
                $reassignAt = $statement.Extent.StartOffset
            }
        }
        $latest = $null
        foreach ($statement in $statements) {
            if ($statement.Extent.StartOffset -le $AfterOffset) {
                continue
            }
            if ($null -ne $reassignAt -and $statement.Extent.StartOffset -ge $reassignAt) {
                continue
            }
            if (-not (Test-AssignmentWritesFilePath $statement $VariableName)) {
                continue
            }
            if ($null -eq $latest -or $statement.Extent.StartOffset -gt $latest.Extent.StartOffset) {
                $latest = $statement
            }
        }
        if ($null -ne $latest) {
            return [pscustomobject]@{
                Value = Expand-StaticExpression $latest.Right
                Offset = $latest.Extent.StartOffset
            }
        }
        $node = $node.Parent
    }
    return $null
}

function Get-SplatExecutableExpression {
    param($CommandAst)

    # The latest FilePath write wins, including a write through another name
    # for the same map. The first positional array is FilePath. A later array
    # is ArgumentList, as is an array after a plain positional argument.
    $namedFilePath = $null
    $namedOffset = -1
    $arrayElement = $null
    $sawPositional = $false
    $elements = @($CommandAst.CommandElements)
    for ($index = 1; $index -lt $elements.Count; $index++) {
        $element = $elements[$index]
        if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
            $role = Get-WrapperParameterRole $element
            $argument = $element.Argument
            $hasSeparateArgument = $null -eq $argument -and
                ($index + 1) -lt $elements.Count -and
                $elements[$index + 1] -isnot [System.Management.Automation.Language.CommandParameterAst]
            if (($role -eq "Selector" -or $role -eq "Value") -and
                $hasSeparateArgument) {
                $index++
            }
            continue
        }
        if ($element -is [System.Management.Automation.Language.VariableExpressionAst] -and
            $element.Splatted) {
            $binding = Resolve-AssignedExpression $CommandAst $element.VariablePath.UserPath
            if ($null -eq $binding) {
                continue
            }
            $effective = $null
            $effectiveOffset = -1
            foreach ($holder in @($binding.Holders)) {
                $write = Get-LatestFilePathWriteValue $CommandAst $holder.Name $holder.Offset
                if ($null -ne $write -and $write.Offset -gt $effectiveOffset) {
                    $effective = $write.Value
                    $effectiveOffset = $write.Offset
                }
            }
            if ($null -eq $effective) {
                $effective = Get-HashtableFilePathExpression $binding.Expression
                $effectiveOffset = 0
            }
            if ($null -ne $effective -and $effectiveOffset -ge $namedOffset) {
                $namedFilePath = $effective
                $namedOffset = $effectiveOffset
                continue
            }
            if (-not $sawPositional -and $null -eq $namedFilePath -and $null -eq $arrayElement) {
                $candidate = Get-FirstArrayElementExpression $binding.Expression
                if ($null -ne $candidate) {
                    $arrayElement = $candidate
                }
            }
            continue
        }
        $sawPositional = $true
    }
    if ($null -ne $namedFilePath) {
        return $namedFilePath
    }
    return $arrayElement
}

function Test-ScriptSplatExecutableContains {
    param($RootAst, $Expression)

    foreach ($command in @($RootAst.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst]
    }, $true))) {
        $name = $command.GetCommandName()
        if ($name -notin @("Start-Process", "start", "saps")) {
            continue
        }
        $hasExplicitSelector = $false
        foreach ($element in @($command.CommandElements)) {
            if ($element -is [System.Management.Automation.Language.CommandParameterAst] -and
                (Get-WrapperParameterRole $element) -eq "Selector") {
                $hasExplicitSelector = $true
                break
            }
        }
        if ($hasExplicitSelector) {
            continue
        }
        if (Test-SplattedFilePathIsUnresolved $command) {
            continue
        }
        $executable = Get-SplatExecutableExpression $command
        if ($null -ne $executable -and (Test-SelectedConstantContains $executable $Expression)) {
            return $true
        }
    }
    return $false
}

function Expand-StaticExpression {
    param($Expression)

    # ([string[]]@('notepad.exe')) is still the array. A cast may sit
    # inside parentheses, and parentheses may sit inside a cast.
    $node = $Expression
    for ($hop = 0; $hop -lt 8 -and $null -ne $node; $hop++) {
        if ($node -is [System.Management.Automation.Language.ConvertExpressionAst]) {
            $node = $node.Child
            continue
        }
        if ($node -is [System.Management.Automation.Language.CommandExpressionAst]) {
            $node = $node.Expression
            continue
        }
        $unwrapped = Get-UnwrappedExpression $node
        if ($null -eq $unwrapped -or
            ($unwrapped.Extent.StartOffset -eq $node.Extent.StartOffset -and
                $unwrapped.Extent.EndOffset -eq $node.Extent.EndOffset)) {
            break
        }
        $node = $unwrapped
    }
    return $node
}

function Get-LatestVariableAssignment {
    param($CommandAst, [string]$VariableName, $BeforeOffset)

    $node = $CommandAst
    while ($null -ne $node) {
        while ($null -ne $node -and
            $node -isnot [System.Management.Automation.Language.NamedBlockAst] -and
            $node -isnot [System.Management.Automation.Language.StatementBlockAst]) {
            $node = $node.Parent
        }
        if ($null -eq $node) {
            return $null
        }
        $latest = $null
        foreach ($statement in @(Get-StatementsBeforeCommand $node.Statements $CommandAst $BeforeOffset)) {
            if ($statement -isnot [System.Management.Automation.Language.AssignmentStatementAst]) {
                continue
            }
            $left = $statement.Left
            if ($left -isnot [System.Management.Automation.Language.VariableExpressionAst] -or
                -not $left.VariablePath.UserPath.Equals(
                    $VariableName,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                continue
            }
            $latest = $statement
        }
        if ($null -ne $latest) {
            return $latest
        }
        $node = $node.Parent
    }
    return $null
}

function Resolve-AssignedExpression {
    param($CommandAst, [string]$VariableName)

    # $launch = $options keeps the hashtable $options had at that assignment.
    # A later $options = @{Wait=$true} does not change $launch.
    $name = $VariableName
    $before = $CommandAst.Extent.StartOffset
    $holders = @()
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    for ($hop = 0; $hop -lt 8; $hop++) {
        if (-not $seen.Add($name)) {
            return $null
        }
        $assignment = Get-LatestVariableAssignment $CommandAst $name $before
        if ($null -eq $assignment) {
            return $null
        }
        $holders += [pscustomobject]@{
            Name = $name
            Offset = $assignment.Extent.StartOffset
        }
        $expr = Expand-StaticExpression $assignment.Right
        if ($expr -is [System.Management.Automation.Language.VariableExpressionAst] -and
            -not $expr.Splatted) {
            $name = $expr.VariablePath.UserPath
            $before = $assignment.Extent.StartOffset
            continue
        }
        return [pscustomobject]@{
            Expression = $expr
            Holders = @($holders)
        }
    }
    return $null
}

function Test-ExpressionIsEstablishedSplatValue {
    param($Expression)

    $node = Expand-StaticExpression $Expression
    if ($null -eq $node) {
        return $false
    }
    if ($node -is [System.Management.Automation.Language.HashtableAst] -or
        $node -is [System.Management.Automation.Language.ArrayExpressionAst] -or
        $node -is [System.Management.Automation.Language.ArrayLiteralAst]) {
        return $true
    }
    return $node -is [System.Management.Automation.Language.UnaryExpressionAst] -and
        $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Comma
}

function Test-CommandHasUnestablishedSplat {
    param($CommandAst)

    foreach ($element in @($CommandAst.CommandElements)) {
        if ($element -isnot [System.Management.Automation.Language.VariableExpressionAst] -or
            -not $element.Splatted) {
            continue
        }
        $binding = Resolve-AssignedExpression $CommandAst $element.VariablePath.UserPath
        $value = $null
        if ($null -ne $binding) {
            $value = $binding.Expression
        }
        if (-not (Test-ExpressionIsEstablishedSplatValue $value)) {
            return $true
        }
    }
    return $false
}

function Get-FirstArrayElementExpression {
    param($ArrayAst)

    $ArrayAst = Expand-StaticExpression $ArrayAst

    # , 'notepad.exe' is a one-element array, the same binding as @('notepad.exe').
    if ($ArrayAst -is [System.Management.Automation.Language.UnaryExpressionAst] -and
        $ArrayAst.Operator -eq [System.Management.Automation.Language.TokenKind]::Comma) {
        return $ArrayAst.Child
    }
    if ($ArrayAst -is [System.Management.Automation.Language.ArrayLiteralAst]) {
        $elements = @($ArrayAst.Elements)
        if ($elements.Count -lt 1) {
            return $null
        }
        return $elements[0]
    }
    if ($ArrayAst -isnot [System.Management.Automation.Language.ArrayExpressionAst]) {
        return $null
    }
    $statements = @($ArrayAst.SubExpression.Statements)
    if ($statements.Count -lt 1) {
        return $null
    }
    $first = $statements[0]
    if ($first -isnot [System.Management.Automation.Language.PipelineAst]) {
        return $null
    }
    $parts = @($first.PipelineElements)
    if ($parts.Count -ne 1 -or
        $parts[0] -isnot [System.Management.Automation.Language.CommandExpressionAst]) {
        return $null
    }
    return $parts[0].Expression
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
                if (-not (Test-ConcatenationNamesCommand $binary) -and
                    -not (Test-ScriptSplatExecutableContains $commandAst $binary)) {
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
