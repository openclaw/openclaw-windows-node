using Xunit;

namespace OpenClaw.Shared.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ResolveExecutablePathCollection
{
    public const string Name = "ResolveExecutable PATH";
}
