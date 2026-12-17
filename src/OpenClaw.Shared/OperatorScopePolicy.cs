// Shared Gateway scope implication for operations requiring operator.read.
// Usage: OperatorScopePolicy.SatisfiesRead(client.GrantedOperatorScopes).
namespace OpenClaw.Shared;

/// <summary>Applies the Gateway's implication rules for the operator.read scope.</summary>
public static class OperatorScopePolicy
{
    private const string AdminScope = "operator.admin";
    private const string ReadScope = "operator.read";
    private const string WriteScope = "operator.write";

    /// <summary>Returns whether the granted scopes satisfy a request for operator.read.</summary>
    /// <remarks>This is distinct from the separate policy for reading local configuration.</remarks>
    public static bool SatisfiesRead(IReadOnlyList<string> grantedScopes)
    {
        var granted = grantedScopes.Select(scope => scope.Trim()).ToArray();
        return granted.Contains(ReadScope, StringComparer.Ordinal) ||
            granted.Contains(WriteScope, StringComparer.Ordinal) ||
            granted.Contains(AdminScope, StringComparer.Ordinal);
    }
}
