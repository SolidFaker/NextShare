namespace NextShare.Core.Networking;

public sealed record InputAcknowledgement(uint EventId, int Result, double ElapsedMs);
