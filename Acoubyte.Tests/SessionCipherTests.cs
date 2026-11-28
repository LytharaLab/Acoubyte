using System.Security.Cryptography;
using Acoubyte.Protocol;
using Xunit;

namespace Acoubyte.Tests;

public sealed class SessionCipherTests
{
    [Fact]
    public void RejectsTamperingReflectionReplayAndForeignSessions()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        byte[] context = RandomNumberGenerator.GetBytes(32);
        using var caller = new SessionCipher(true, secret, context, [], []);
        using var answer = new SessionCipher(false, secret, context, [], []);
        using var foreign = new SessionCipher(false, secret, RandomNumberGenerator.GetBytes(32), [], []);
        byte[] valid = caller.Seal(Wire.Kind.Poll, "微弱的音频"u8);
        byte[] tampered = valid.ToArray();
        tampered[^1] ^= 0x33;

        Assert.Equal(caller.Fingerprint, answer.Fingerprint);
        Assert.False(caller.TryOpen(valid, out _));
        Assert.False(foreign.TryOpen(valid, out _));
        Assert.False(answer.TryOpen(tampered, out _));
        Assert.True(answer.TryOpen(valid, out byte[] decoded));
        Assert.True(decoded.AsSpan().SequenceEqual("微弱的音频"u8));
        Assert.False(answer.TryOpen(valid, out _));
    }
}
