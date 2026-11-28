using Xunit;

namespace Acoubyte.Tests;

// Simulated modem sessions share wall-clock timing with the audio test thread pool.
[CollectionDefinition("Signed session timing", DisableParallelization = true)]
public sealed class SignedSessionCollection;
