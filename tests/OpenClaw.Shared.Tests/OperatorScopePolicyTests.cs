using OpenClaw.Shared;

namespace OpenClaw.Shared.Tests;

public sealed class OperatorScopePolicyTests
{
    [Theory]
    [InlineData("operator.read", true)]
    [InlineData("operator.write", true)]
    [InlineData("operator.admin", true)]
    [InlineData("operator.pairing", false)]
    [InlineData("node.invoke", false)]
    [InlineData("Operator.Write", false)]
    [InlineData(" operator.write ", true)]
    public void SatisfiesRead_UsesGatewayReadScopeImplications(string grantedScope, bool expected) =>
        Assert.Equal(expected, OperatorScopePolicy.SatisfiesRead([grantedScope]));
}
