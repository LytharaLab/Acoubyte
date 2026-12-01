namespace Acoubyte.Protocol;

internal sealed record LinkActivity(string Sending, string Waiting = "", PlaybackProgress? Playback = null, long? WaitUntil = null);
