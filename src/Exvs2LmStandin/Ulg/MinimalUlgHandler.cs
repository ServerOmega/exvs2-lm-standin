namespace Exvs2LmStandin.Ulg;

/// <summary>
/// Builds the smallest replies needed for an online-only boot.
/// Bodies are zeroed placeholders sized so the wrapped c4 payload matches the observed length so we never echo
/// card or player identifiers from a capture.
/// </summary>
public sealed class MinimalUlgHandler
{
    public TestModeSettings TestMode { get; }

    public MinimalUlgHandler(TestModeSettings? testMode = null)
    {
        TestMode = testMode ?? new TestModeSettings();
    }

    public bool NeedsReply(UlgMessage incoming) => incoming.Id is
        UlgIds.Keepalive or
        UlgIds.BootInfoRequest or
        UlgIds.ReportSoftwareVersion or
        UlgIds.EntryCard or
        UlgIds.EntryPrepare or
        UlgIds.Empty or
        UlgIds.RequestLmSchedule or
        UlgIds.NoticeTestModeData;

    public UlgMessage? TryReply(UlgMessage incoming)
    {
        return incoming.Id switch
        {
            UlgIds.Keepalive => BuildTerminalState(incoming),
            UlgIds.BootInfoRequest => PlaceHolder(UlgIds.BootInfoReply, flag: 0, bodyLength: 232),
            UlgIds.ReportSoftwareVersion => PlaceHolder(UlgIds.ReportSoftwareVersion, flag: 1, bodyLength: 80),
            UlgIds.EntryCard => PlaceHolder(UlgIds.EntryCardReply, flag: 0, bodyLength: 72),
            UlgIds.EntryPrepare => PlaceHolder(UlgIds.EntryPrepareReply, flag: 0, bodyLength: 152),
            UlgIds.Empty => PlaceHolder(UlgIds.Empty, flag: 1, bodyLength: Math.Max(0, incoming.Body.Length)),
            UlgIds.RequestLmSchedule => PlaceHolder(UlgIds.RequestLmSchedule, flag: 1, bodyLength: Math.Max(0, incoming.Body.Length)),
            UlgIds.NoticeTestModeData => BuildTestModeReply(),
            // The cab sends id 31 (flag 1) after every LM message as an app-level ack; the real LM never answers it.
            _ => null
        };
    }

    /// <summary>LM terminal id used in state replies: 0x40, 0x64, 0x02, last IP octet (as the real LM).</summary>
    public uint LmTerminalId { get; set; } = 0xF5026440;

    private uint _handle = (uint)Random.Shared.Next(0x10000000, 0x7FFFFFFF);

    /// <summary>
    /// Every reply list for a request: the real LM answers cab id 8 (state report) with id 4 (state) + id 31 (flag 1).
    /// </summary>
    public IReadOnlyList<UlgMessage> Replies(UlgMessage incoming)
    {
        var r = TryReply(incoming);
        if (r is null) return Array.Empty<UlgMessage>();
        if (incoming.Id == UlgIds.Keepalive)
            return new[] { r, PlaceHolder(UlgIds.NoticeTournamentState, flag: 1, bodyLength: 24) };
        return new[] { r };
    }

    /// <summary>
    /// Id 4 body (wrapped len 56), from real-LM captures. Body offset = payload offset - 8.
    /// payload +16 = 0x006d6a80 (constant), +24 = cab terminal id (echo of id 8 +24), +28 = state, +29 = echo,
    /// +36 = peer/LM id, +40 = handle or 0xffffffff. Cab state 11 -> 3 (+handle), 2 -> 2, 6/8 -> 11 (+LM id).
    /// </summary>
    public UlgMessage BuildTerminalState(UlgMessage keepalive)
    {
        var body = new byte[48];
        var src = keepalive.Body; // payload offset N == body offset N-8
        byte At(int payloadOffset) => payloadOffset - 8 < src.Length && payloadOffset >= 8 ? src[payloadOffset - 8] : (byte)0;
        void Put(int payloadOffset, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(payloadOffset - 8), v);
        Put(16, 0x006D6A80);
        for (var i = 0; i < 4; i++) body[24 - 8 + i] = At(24 + i);
        var cabState = At(28);
        body[29 - 8] = At(29);
        switch (cabState)
        {
            case 11:
                body[28 - 8] = 3;
                Put(40, _handle);
                break;
            case 6:
            case 8:
                body[28 - 8] = 11;
                Put(36, LmTerminalId);
                Put(40, 0xFFFFFFFF);
                break;
            default:
                body[28 - 8] = cabState;
                Put(40, 0xFFFFFFFF);
                break;
        }

        return new UlgMessage { Id = UlgIds.KeepaliveReply, Flag = 0, Body = body };
    }

    public UlgMessage BuildTestModeReply()
    {
        // Structured body we control: magic + battleMode + totalConnectionNum.
        // A real cabinet may need a different layout; this is a placeholder for tests
        // and for a future capture-driven mapping.
        var body = new byte[32];
        body[0] = (byte)'T';
        body[1] = (byte)'M';
        body[2] = 0x01;
        body[4] = (byte)(TestMode.BattleMode & 0xFF);
        body[8] = (byte)(TestMode.TotalConnectionNum & 0xFF);
        return new UlgMessage { Id = UlgIds.NoticeTestModeData, Flag = 1, Body = body };
    }

    private static UlgMessage PlaceHolder(ushort id, ushort flag, int bodyLength)
    {
        return new UlgMessage { Id = id, Flag = flag, Body = new byte[bodyLength] };
    }
}
