using Xunit;

namespace Sic.Core.Tests;

/// <summary>
/// The classes whose tests meet a limit of the app's on the real clock: the 5 seconds of a bridge's handshake (BridgeProtocol.HandshakeTimeout), or those
/// <c>sic</c> has to connect over a pipe and the 2 it waits for the rules (SicCommands.RulesTimeout). The suite keeps every core busy, and such a limit
/// then ran out before the other end had its turn (December 23, 2026). They run after the parallel part, one at a time. A test on a clock moved by hand
/// (<see cref="ManualTime"/>) needs none of this.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealTimeLimits
{
    public const string Name = "Real-time limits";
}
