using System;

namespace Gekpull.Models;

public enum TrafficKind { Tx, Rx, Info, Error }

/// <summary>
/// One line in the communication log: a raw frame (Data) or a message.
/// Protocol: the framing of Data, if known (null = guess from the bytes).
/// IsRequest: whether Data is a request; null = Tx is a request and Rx a response (the master's view).
/// A slave/simulator should pass IsRequest: true for the frames it receives.
/// Source: short tag of who logged it (null = the poll master, "SIM" = slave simulator); requests and
/// responses are paired per source.
/// </summary>
public sealed record TrafficEntry(DateTime Timestamp, TrafficKind Kind, byte[]? Data = null, string? Message = null,
    FrameProtocol? Protocol = null, bool? IsRequest = null, string? Source = null);
