using System;

namespace Gekpull.Models;

public enum TrafficKind { Tx, Rx, Info, Error }

/// <summary>One line in the communication log: a raw frame (Data) or a message.</summary>
public sealed record TrafficEntry(DateTime Timestamp, TrafficKind Kind, byte[]? Data = null, string? Message = null);
