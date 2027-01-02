// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The defaults and ceilings of spec/session.md section 12 (OT-SES-950).</summary>
public static class SessionLimits
{
    /// <summary>Payload of a <c>MESSAGE</c>, a <c>DATA</c> or a <c>PUSH</c>: 4 MiB, also the ceiling.</summary>
    public const int MessagePayload = 4 * 1024 * 1024;

    /// <summary>Default operation message limit for a <c>file-download</c> or <c>file-upload</c>: 4 MiB (OT-SES-328).</summary>
    public const int FileMessageLimitBytes = 4 * 1024 * 1024;

    /// <summary>Floor of <c>fileMessageLimitBytes</c>: 98,304 bytes (96 KiB, OT-SES-328).</summary>
    public const int FileMessageLimitFloorBytes = 98_304;

    /// <summary><c>OPEN</c> after a stream opened, in seconds. The server resets <c>timeout</c> (OT-SES-510).</summary>
    public const int OpenTimeoutSeconds = 10;

    /// <summary>Payload of <c>HELLO</c>, <c>AUTHENTICATE</c>, <c>AUTHENTICATED</c>, <c>REFRESH</c>, <c>REFRESHED</c> and <c>OPEN</c>: 16 KiB.</summary>
    public const int ControlPayload = 16 * 1024;

    /// <summary>
    /// What a held frame counts beyond its payload against the per-session byte budget (OT-SES-930): 64 bytes, for the frame
    /// header and the object that holds it.
    /// </summary>
    internal const int HeldFrameOverhead = 64;

    /// <summary>
    /// What a whole frame (the type byte, the length and the payload) counts against the per-session byte budget while a
    /// side holds it, to send or received: its payload plus <see cref="HeldFrameOverhead"/> (OT-SES-930). The type byte and
    /// the length are inside the 64 bytes. A frame cut short inside its header has no payload.
    /// </summary>
    internal static int HeldFrameCharge(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 2)
        {
            return HeldFrameOverhead;
        }

        var header = 1 + (1 << (frame[1] >> 6));
        return Math.Max(0, frame.Length - header) + HeldFrameOverhead;
    }

    /// <summary>Payload of a <c>PROBLEM</c>: 64 KiB.</summary>
    public const int ProblemPayload = 64 * 1024;

    /// <summary>Ceiling of every frame: 16 MiB (OT-WIRE-602, OT-SES-101).</summary>
    public const int FrameCeiling = 16 * 1024 * 1024;

    /// <summary>A bearer token is 1 to 8,192 UTF-8 bytes (OT-SES-111).</summary>
    public const int TokenUtf8Bytes = 8192;

    /// <summary>
    /// Operation streams that a WebSocket side reset and whose answer it has not read, at most, for a server and a client
    /// alike (OT-SES-923). A fixed number: it is no option. The reset that would make the next one closes the session
    /// <c>overloaded</c> instead.
    /// </summary>
    internal const int ResetIdsAwaitingAnswer = 1024;

    /// <summary>Operation streams open at once per session (OT-SES-951).</summary>
    public const int OperationStreams = 98;

    /// <summary>Handshake: <c>HELLO</c> and <c>AUTHENTICATE</c> after the session is established, in seconds.</summary>
    public const int HandshakeTimeoutSeconds = 10;

    /// <summary>Ceiling of the client's <c>handshakeTimeout</c>, in seconds (OT-SES-228, section 12).</summary>
    public const int HandshakeTimeoutCeilingSeconds = 30;

    /// <summary>Default WebTransport idle timeout, in seconds (OT-SES-021). The floor is the same value.</summary>
    public const int IdleTimeoutSeconds = 30;

    /// <summary>Floor of <c>idleTimeout</c>, in seconds. Below this is refused before serving (OT-SES-021).</summary>
    public const int IdleTimeoutFloorSeconds = 30;

    /// <summary>
    /// Default WebTransport keep-alive interval, in seconds (OT-SES-021). Also the maximum: the server must not
    /// send this traffic less often.
    /// </summary>
    public const int KeepAliveIntervalSeconds = 10;

    /// <summary>Minimum <c>keepAliveInterval</c>, in seconds. Below this is refused before serving (OT-SES-021).</summary>
    public const int KeepAliveIntervalMinimumSeconds = 1;

    /// <summary>Maximum <c>keepAliveInterval</c>, in seconds (OT-SES-021).</summary>
    public const int KeepAliveIntervalMaximumSeconds = 10;

    /// <summary>
    /// Default WebSocket ping interval, in seconds (OT-SES-940). Also the maximum: the server must not
    /// send these pings less often.
    /// </summary>
    public const int WebSocketPingIntervalSeconds = 15;

    /// <summary>Minimum <c>webSocketPingInterval</c>, in seconds. Below this is refused before serving (OT-SES-940).</summary>
    public const int WebSocketPingIntervalMinimumSeconds = 1;

    /// <summary>Maximum <c>webSocketPingInterval</c>, in seconds (OT-SES-940).</summary>
    public const int WebSocketPingIntervalMaximumSeconds = 15;

    /// <summary>
    /// Seconds since anything was received on the WebSocket, ping and pong included, after which the side
    /// closes with no status code (OT-SES-940).
    /// </summary>
    public const int WebSocketSilenceSeconds = 30;

    /// <summary>Default credential lifetime from the moment the server accepted the token, in hours.</summary>
    public const int MaximumCredentialLifetimeHours = 1;

    /// <summary>Floor of <c>maximumCredentialLifetime</c>, in seconds: the floor of the refresh schedule (OT-SES-224).</summary>
    internal const int MaximumCredentialLifetimeFloorSeconds = 30;

    /// <summary>
    /// Ceiling of <c>maximumCredentialLifetime</c> and of <c>expiresIn</c>, in hours (OT-SES-224, OT-SES-111).
    /// </summary>
    internal const int MaximumCredentialLifetimeCeilingHours = 24;

    /// <summary>Default grace after the credential's expiry, in seconds.</summary>
    public const int ExpiryGraceSeconds = 5;

    /// <summary>Ceiling of the expiry grace, in seconds.</summary>
    public const int ExpiryGraceCeilingSeconds = 30;

    /// <summary>Minimum seconds between accepted <c>REFRESH</c> frames (OT-SES-252 check 1).</summary>
    public const int RefreshMinIntervalSeconds = 5;

    /// <summary>
    /// Default seconds a re-judge waits for a live stream to stop writing and for its handler to return
    /// (OT-SES-259). Unset <c>SessionOptions.RejudgeDeadline</c> is this value.
    /// </summary>
    public const int RejudgeDeadlineSeconds = 5;

    /// <summary>Ceiling of <c>rejudgeDeadline</c>, in seconds (OT-SES-259).</summary>
    public const int RejudgeDeadlineCeilingSeconds = 30;

    /// <summary>
    /// Default seconds the credential validation and the refresh policy hook of one <c>REFRESH</c> may take
    /// together (OT-SES-261), the handshake budget of OT-SES-222. Unset
    /// <c>SessionOptions.RefreshValidationDeadline</c> is this value.
    /// </summary>
    public const int RefreshValidationDeadlineSeconds = 10;

    /// <summary>Ceiling of <c>refreshValidationDeadline</c>, in seconds (OT-SES-261).</summary>
    public const int RefreshValidationDeadlineCeilingSeconds = 30;

    /// <summary>
    /// Default of the server option <c>terminalWriteDeadline</c>, in seconds: the time a terminal frame the server writes on an
    /// operation stream has, from the decision to write it (OT-SES-944).
    /// </summary>
    public const int TerminalWriteDeadlineSeconds = 5;

    /// <summary>Ceiling of <c>terminalWriteDeadline</c>, in seconds (OT-SES-944).</summary>
    public const int TerminalWriteDeadlineCeilingSeconds = 30;

    /// <summary>
    /// Default of the server option <c>rateLimitTimeout</c>, in milliseconds: how long the server waits for an
    /// optional per-call rate-limit check before treating it as timed out (OT-SES-317, OT-SES-803, point P140).
    /// </summary>
    internal const int RateLimitTimeoutMilliseconds = 20;

    /// <summary>
    /// Bytes buffered per session, received and queued to send. Past this the session closes
    /// <c>overloaded</c> (section 12, OT-SES-950).
    /// </summary>
    public const int SessionBufferedBytes = 16 * 1024 * 1024;

    /// <summary>Calls queued on one client channel before <c>client-too-slow</c> (OT-SES-613). A server may not raise it.</summary>
    public const int ClientChannelQueueCalls = 1024;

    /// <summary>Payload bytes queued on one client channel before <c>client-too-slow</c> (OT-SES-613). The ceiling is the message limit.</summary>
    public const int ClientChannelQueueBytes = MessagePayload;

    /// <summary>A started frame, in seconds. The server resets <c>timeout</c> (OT-SES-510).</summary>
    public const int StartedFrameSeconds = 30;

    /// <summary>
    /// A post-authentication control-stream write the transport has not taken, in seconds: fixed, no option
    /// (OT-SES-945). Same duration as <see cref="StartedFrameSeconds"/> and the WebSocket bound of OT-SES-943 for
    /// post-authentication control frames. The answering <c>HELLO</c> is OT-SES-222; a refusing <c>PROBLEM</c> 401 after
    /// a taken answering <c>HELLO</c> is <see cref="RefusingProblemWriteSeconds"/> (OT-SES-221).
    /// </summary>
    internal const int ControlStreamWriteSeconds = 30;

    /// <summary>
    /// A refusing <c>PROBLEM</c> 401 of OT-SES-221 the transport has not taken after the answering <c>HELLO</c> was
    /// taken, in seconds: fixed, no option (Point P148).
    /// </summary>
    internal const int RefusingProblemWriteSeconds = 5;

    /// <summary>
    /// Sending a WebTransport close capsule on every session close, in seconds (OT-SES-240). Matches the WebSocket close
    /// frame bound of OT-SES-942.
    /// </summary>
    internal const int CloseCapsuleSeconds = 2;

    /// <summary>Maximum <c>REFRESH</c> frames in sixty seconds (OT-SES-256).</summary>
    public const int RefreshFloodCount = 10;

    /// <summary>The window of the <c>REFRESH</c> flood count, in seconds.</summary>
    public const int RefreshFloodWindowSeconds = 60;

    /// <summary>Default client <c>refreshBeforeExpiration</c>, in minutes (OT-SES-258).</summary>
    public const int RefreshBeforeExpirationMinutes = 5;

    /// <summary>The payload limit of <paramref name="type"/>, or <paramref name="messageLimit"/> for <c>MESSAGE</c>, <c>DATA</c> and <c>PUSH</c>.</summary>
    /// <param name="type">The frame type.</param>
    /// <param name="messageLimit">The operation's message limit; at most <see cref="MessagePayload"/>.</param>
    /// <returns>The limit in bytes; 0 for <c>END</c> and <c>DRAIN</c>, 1 for <c>RESET</c>.</returns>
    public static int PayloadLimit(FrameType type, int messageLimit) =>
        type switch
        {
            FrameType.End or FrameType.Drain => 0,
            FrameType.Reset => 1,
            FrameType.Problem => ProblemPayload,
            FrameType.Message or FrameType.Data or FrameType.Push => messageLimit,
            _ => ControlPayload,
        };
}
