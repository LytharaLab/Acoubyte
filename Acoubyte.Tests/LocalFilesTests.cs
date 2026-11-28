using Acoubyte.Storage;
using Xunit;

namespace Acoubyte.Tests;

public sealed class LocalFilesTests
{
    [Fact]
    public void RootDefaultsToAcoubyteDataUnderTheWorkingDirectory()
    {
        string? custom = Environment.GetEnvironmentVariable("ACOUBYTE_DATA_DIR");
        string expected = custom is { Length: > 0 }
            ? Path.GetFullPath(custom)
            : Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "AcoubyteData"));
        Assert.Equal(expected, LocalFiles.Root);
    }
}
