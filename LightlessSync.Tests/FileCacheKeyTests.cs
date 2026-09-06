using LightlessSync.FileCache;

namespace LightlessSync.Tests;

public class FileCacheKeyTests
{
    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public void AlreadyNormalizedHashReusesOriginalString(int length)
    {
        var hash = new string('A', length);

        Assert.True(FileCacheKey.TryNormalizeHash(hash, out var normalized));
        Assert.Same(hash, normalized);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public void StringAndSpanOverloadsPreserveNormalizationBehavior(int length)
    {
        var expected = string.Concat(Enumerable.Repeat("0123456789ABCDEF", 4))[..length];
        foreach (var hash in new[]
                 {
                     expected,
                     expected.ToLowerInvariant(),
                     expected[..10].ToLowerInvariant() + expected[10..],
                     " \t" + expected + "\r\n",
                     "\u2003" + expected.ToLowerInvariant() + "\u2003"
                 })
        {
            Assert.True(FileCacheKey.TryNormalizeHash(hash, out var fromString));
            Assert.True(FileCacheKey.TryNormalizeHash(hash.AsSpan(), out var fromSpan));
            Assert.Equal(expected, fromString);
            Assert.Equal(expected, fromSpan);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    [InlineData("ABC")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("GAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(" AAAAAAAAAAAAAAAAAAA AAAAAAAAAAAAAAAAAAAA ")]
    [InlineData("ＡAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void InvalidHashesAreRejectedByBothOverloads(string? hash)
    {
        Assert.False(FileCacheKey.TryNormalizeHash(hash, out var fromString));
        Assert.False(FileCacheKey.TryNormalizeHash(hash.AsSpan(), out var fromSpan));
        Assert.Equal(string.Empty, fromString);
        Assert.Equal(string.Empty, fromSpan);
    }
}
