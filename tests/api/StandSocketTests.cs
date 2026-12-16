using MiGO.Stand;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandSocketTests
{
    [Theory]
    [InlineData("/tmp/migo-stand-fixture_123", true)]
    [InlineData("/tmp/.stand-temp/runner-2/migo-stand-fixture", true)]
    [InlineData("/tmp/migo-stand-fixture,extra", false)]
    [InlineData("/tmp/stand,temp/migo-stand-fixture", false)]
    [InlineData("/tmp/stand,temp/nested/migo-stand-fixture", false)]
    [InlineData("/tmp/stand:temp/migo-stand-fixture", false)]
    [InlineData("/tmp/stand;temp/migo-stand-fixture", false)]
    [InlineData("/tmp/stand temp/migo-stand-fixture", false)]
    [InlineData("tmp/migo-stand-fixture", false)]
    [InlineData("", false)]
    public void CanonicalPathMustBeAnUnambiguousSingleUnixHost(string path, bool allowed) =>
        Assert.Equal(allowed, StandSocket.IsSingleUnixHostPath(path));
}
