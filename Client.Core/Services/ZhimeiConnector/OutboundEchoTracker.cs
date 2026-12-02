using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Client.Services.WeChat4Db;

namespace Client.Services.ZhimeiConnector
{
    /// <summary>
    /// Thread-safe, row-identity-backed outbound echo suppression tracker for personal WeChat and WeCom.
    /// <para>
    /// Connector-dispatched messages arm a single logical <see cref="EchoTicket"/> across all target aliases
    /// (e.g., WeCom <c>peerId</c> + <c>S:...</c>) and fallback content types (e.g., WeChat native <c>audio</c> + <c>file</c>).
    /// Once DB/WAL verification or the first delta observation identifies the exact local DB row
    /// <c>(Platform, TargetId, Shard, LocalId)</c>, suppression transfers permanently (bounded FIFO LRU) to that
    /// immutable row identity and the ticket is immediately retired—preventing <c>wx4:l:</c> -&gt; <c>wx4:s:</c>
    /// duplicate echoes while ensuring genuine phone/other-device self-sent messages (even with identical text)
    /// always sync upstream.
    /// </para>
    /// </summary>
    internal sealed partial class OutboundEchoTracker
    {
        private const int MaxActiveTickets = 512;
        private const int MaxSuppressedRows = 16_384;
        private const int MaxNormalizedTextLength = 512;
        private const int MaxAtPrefixScanChars = 128;

        private static readonly SearchValues<char> AtMentionSeparators =
            SearchValues.Create(" \u2005\u00A0\t\r\n");

        private const int StateActive = 0;
        private const int StateConsumed = 1;
        private const int StateCancelled = 2;

        [GeneratedRegex(@"(?:_(?:r\d+_\d+|m\d+|q\d+))+$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
        private static partial Regex RetrySuffixRegex();

        private readonly object _gate = new();
        private readonly List<EchoTicket> _tickets = [];
        private readonly HashSet<EchoRowKey> _suppressedRows = [];
        private readonly Queue<EchoRowKey> _suppressedRowOrder = new();
        private long _nextTicketId;

        private readonly record struct EchoRowKey(string Platform, string TargetId, int Shard, long LocalId);

        private sealed class EchoTicket
        {
            public required long Id { get; init; }
            public required string Platform { get; init; }
            public required HashSet<string> TargetIds { get; init; }
            public required HashSet<string> ContentTypes { get; init; }
            public required string NormalizedBody { get; init; }
            public string NormalizedFullText { get; set; } = string.Empty;
            public required bool HasAtMentions { get; init; }
            public required string BaseDownlinkId { get; init; }
            public required DateTimeOffset CreatedUtc { get; init; }
            public DateTimeOffset ExpiresUtc { get; set; }
            public int State { get; set; } = StateActive;
        }

        public long ArmTicket(
            string platform,
            IReadOnlyList<string> targetIds,
            IReadOnlyList<string> contentTypes,
            string? rawTextContent,
            bool hasAtMentions,
            string? downlinkMessageId = null,
            DateTimeOffset? utcNow = null)
        {
            string normPlatform = NormalizePlatform(platform);
            var normTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in targetIds)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    normTargets.Add(trimmed);
                }
            }

            var normTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawType in contentTypes)
            {
                string normType = ZhimeiImProtocol.NormalizeContentType(rawType);
                if (!string.IsNullOrEmpty(normType))
                {
                    normTypes.Add(normType);
                }
            }

            if (string.IsNullOrEmpty(normPlatform) || normTargets.Count == 0 || normTypes.Count == 0)
            {
                return 0;
            }

            bool isText = normTypes.Contains("text");
            string normBody = isText
                ? NormalizeTextForEcho(normPlatform, rawTextContent, stripLeadingAtMentions: false)
                : string.Empty;
            string baseId = ExtractBaseDownlinkId(downlinkMessageId);
            DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
            TimeSpan ttl = TimeSpan.FromSeconds(isText ? 75 : 60);

            lock (_gate)
            {
                PruneExpiredOrInactiveLocked(now);
                while (_tickets.Count >= MaxActiveTickets)
                {
                    _tickets[0].State = StateCancelled;
                    _tickets.RemoveAt(0);
                }

                long id = ++_nextTicketId;
                _tickets.Add(new EchoTicket
                {
                    Id = id,
                    Platform = normPlatform,
                    TargetIds = normTargets,
                    ContentTypes = normTypes,
                    NormalizedBody = normBody,
                    HasAtMentions = hasAtMentions,
                    BaseDownlinkId = baseId,
                    CreatedUtc = now,
                    ExpiresUtc = now + ttl
                });
                return id;
            }
        }

        public void ConfirmDelivery(
            long ticketId,
            string platform,
            IReadOnlyList<string> targetIds,
            IReadOnlyList<(int Shard, long LocalId)> confirmedRows,
            string? effectiveSentText = null,
            DateTimeOffset? utcNow = null)
        {
            string normPlatform = NormalizePlatform(platform);
            DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;

            lock (_gate)
            {
                EchoTicket? ticket = FindTicketByIdLocked(ticketId);

                var allTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in targetIds)
                {
                    string trimmed = (raw ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        allTargets.Add(trimmed);
                    }
                }
                if (ticket is not null)
                {
                    foreach (string tid in ticket.TargetIds)
                    {
                        allTargets.Add(tid);
                    }
                }

                bool boundAnyRow = false;
                foreach (var (shard, localId) in confirmedRows)
                {
                    if (localId <= 0) continue;
                    boundAnyRow = true;
                    foreach (string tid in allTargets)
                    {
                        AddSuppressedRowLocked(normPlatform, tid, shard, localId);
                    }
                }

                if (boundAnyRow)
                {
                    if (ticket is not null && ticket.State == StateActive)
                    {
                        ticket.State = StateConsumed;
                    }

                    string baseId = ticket?.BaseDownlinkId ?? string.Empty;
                    if (!string.IsNullOrEmpty(baseId))
                    {
                        DateTimeOffset graceThreshold = now.AddSeconds(5);
                        foreach (var other in _tickets)
                        {
                            if (other.Id != ticketId &&
                                other.State == StateActive &&
                                string.Equals(other.BaseDownlinkId, baseId, StringComparison.OrdinalIgnoreCase) &&
                                other.ExpiresUtc <= graceThreshold)
                            {
                                other.State = StateConsumed;
                            }
                        }
                    }
                }
                else if (ticket is not null && ticket.State == StateActive)
                {
                    if (!string.IsNullOrWhiteSpace(effectiveSentText))
                    {
                        ticket.NormalizedFullText = NormalizeTextForEcho(
                            normPlatform,
                            effectiveSentText,
                            stripLeadingAtMentions: false);
                    }

                    DateTimeOffset fallbackCap = now.AddSeconds(15);
                    if (ticket.ExpiresUtc > fallbackCap)
                    {
                        ticket.ExpiresUtc = fallbackCap;
                    }
                }

                PruneExpiredOrInactiveLocked(now);
            }
        }

        public void DowngradeToShortGrace(long ticketId, TimeSpan grace, DateTimeOffset? utcNow = null)
        {
            if (ticketId <= 0) return;
            DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;
            TimeSpan safeGrace = grace < TimeSpan.Zero ? TimeSpan.Zero : grace;

            lock (_gate)
            {
                EchoTicket? ticket = FindTicketByIdLocked(ticketId);
                if (ticket is not null && ticket.State == StateActive)
                {
                    DateTimeOffset cap = now + safeGrace;
                    if (ticket.ExpiresUtc > cap)
                    {
                        ticket.ExpiresUtc = cap;
                    }
                }
            }
        }

        public void CancelTicket(long ticketId)
        {
            if (ticketId <= 0) return;

            lock (_gate)
            {
                for (int i = _tickets.Count - 1; i >= 0; i--)
                {
                    if (_tickets[i].Id == ticketId)
                    {
                        _tickets[i].State = StateCancelled;
                        _tickets.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        public bool TrySuppressIncomingObservation(
            string platform,
            string targetId,
            int shard,
            long localId,
            string contentType,
            string? content,
            string? secondaryTargetId = null,
            DateTimeOffset? utcNow = null)
        {
            string normPlatform = NormalizePlatform(platform);
            string primary = (targetId ?? string.Empty).Trim();
            string secondary = (secondaryTargetId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normPlatform) || (string.IsNullOrEmpty(primary) && string.IsNullOrEmpty(secondary)))
            {
                return false;
            }

            string normType = ZhimeiImProtocol.NormalizeContentType(contentType);
            DateTimeOffset now = utcNow ?? DateTimeOffset.UtcNow;

            lock (_gate)
            {
                if (localId > 0)
                {
                    bool rowMatched =
                        (!string.IsNullOrEmpty(primary) &&
                         _suppressedRows.Contains(MakeRowKey(normPlatform, primary, shard, localId))) ||
                        (!string.IsNullOrEmpty(secondary) &&
                         _suppressedRows.Contains(MakeRowKey(normPlatform, secondary, shard, localId)));
                    if (rowMatched)
                    {
                        return true;
                    }
                }

                PruneExpiredOrInactiveLocked(now);

                bool isText = normType == "text";
                string? obsNoStrip = null;
                string? obsStripped = null;

                for (int i = 0; i < _tickets.Count; i++)
                {
                    var ticket = _tickets[i];
                    if (ticket.State != StateActive || ticket.ExpiresUtc <= now) continue;
                    if (!string.Equals(ticket.Platform, normPlatform, StringComparison.Ordinal)) continue;

                    bool targetMatch =
                        (!string.IsNullOrEmpty(primary) && ticket.TargetIds.Contains(primary)) ||
                        (!string.IsNullOrEmpty(secondary) && ticket.TargetIds.Contains(secondary));
                    if (!targetMatch) continue;
                    if (!ticket.ContentTypes.Contains(normType)) continue;

                    if (isText)
                    {
                        obsNoStrip ??= NormalizeTextForEcho(normPlatform, content, stripLeadingAtMentions: false);
                        if (string.IsNullOrEmpty(obsNoStrip)) continue;

                        bool matched = false;
                        if (!string.IsNullOrEmpty(ticket.NormalizedFullText) &&
                            string.Equals(obsNoStrip, ticket.NormalizedFullText, StringComparison.Ordinal))
                        {
                            matched = true;
                        }
                        else if (!string.IsNullOrEmpty(ticket.NormalizedBody))
                        {
                            if (string.Equals(obsNoStrip, ticket.NormalizedBody, StringComparison.Ordinal))
                            {
                                matched = true;
                            }
                            else if (ticket.HasAtMentions)
                            {
                                obsStripped ??= NormalizeTextForEcho(normPlatform, content, stripLeadingAtMentions: true);
                                if (string.Equals(obsStripped, ticket.NormalizedBody, StringComparison.Ordinal) ||
                                    MatchesLeadingAtMentionBody(normPlatform, content, ticket.NormalizedBody))
                                {
                                    matched = true;
                                }
                            }
                        }

                        if (!matched) continue;
                    }

                    ticket.State = StateConsumed;
                    _tickets.RemoveAt(i);

                    if (localId > 0)
                    {
                        foreach (string tid in ticket.TargetIds)
                        {
                            AddSuppressedRowLocked(normPlatform, tid, shard, localId);
                        }
                        if (!string.IsNullOrEmpty(primary))
                        {
                            AddSuppressedRowLocked(normPlatform, primary, shard, localId);
                        }
                        if (!string.IsNullOrEmpty(secondary))
                        {
                            AddSuppressedRowLocked(normPlatform, secondary, shard, localId);
                        }
                    }

                    return true;
                }

                return false;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _tickets.Clear();
                _suppressedRows.Clear();
                _suppressedRowOrder.Clear();
            }
        }

        internal static string NormalizeTextForEcho(string platform, string? raw, bool stripLeadingAtMentions)
        {
            string s = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(s)) return string.Empty;

            if (string.Equals(platform, "wechat", StringComparison.OrdinalIgnoreCase))
            {
                s = WeChat4EmojiMap.FormatWeChatFaces(s);
            }

            if (stripLeadingAtMentions)
            {
                while (s.StartsWith('@') || s.StartsWith('＠'))
                {
                    int sep = s.IndexOfAny([' ', '\u2005', '\u00A0', '\t', '\r', '\n']);
                    if (sep <= 0 || sep >= s.Length - 1) break;
                    s = s[(sep + 1)..].TrimStart();
                }
            }

            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (!char.IsWhiteSpace(c) && c is not ('\u2005' or '\u200B' or '\uFE0F'))
                {
                    sb.Append(char.ToLowerInvariant(c));
                    if (sb.Length >= MaxNormalizedTextLength)
                    {
                        break;
                    }
                }
            }

            if (sb.Length >= MaxNormalizedTextLength && char.IsHighSurrogate(sb[MaxNormalizedTextLength - 1]))
            {
                sb.Length = MaxNormalizedTextLength - 1;
            }

            return sb.ToString();
        }

        private static bool MatchesLeadingAtMentionBody(string normPlatform, string? rawContent, string normalizedBody)
        {
            if (string.IsNullOrWhiteSpace(rawContent) || string.IsNullOrEmpty(normalizedBody))
            {
                return false;
            }

            string s = rawContent.TrimStart();
            if (!s.StartsWith('@') && !s.StartsWith('＠'))
            {
                return false;
            }

            if (string.Equals(normPlatform, "wechat", StringComparison.OrdinalIgnoreCase))
            {
                s = WeChat4EmojiMap.FormatWeChatFaces(s);
            }

            // Scan separator boundaries within a bounded leading @-mention prefix (up to MaxAtPrefixScanChars after '@').
            // Slicing s[i..] BEFORE normalization ensures the 512-char cap applies only to the body (never mid-word EndsWith).
            int limit = Math.Min(s.Length, MaxAtPrefixScanChars + 1);
            int i = 1;
            while (i < limit)
            {
                if (AtMentionSeparators.Contains(s[i]))
                {
                    while (i < s.Length && AtMentionSeparators.Contains(s[i]))
                    {
                        i++;
                    }
                    if (i >= s.Length) break;

                    string candidateSuffix = s[i..];
                    string candidateNorm = NormalizeTextForEcho(normPlatform, candidateSuffix, stripLeadingAtMentions: false);
                    if (string.Equals(candidateNorm, normalizedBody, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                else
                {
                    i++;
                }
            }

            return false;
        }

        private static string NormalizePlatform(string? platform) =>
            (platform ?? string.Empty).Trim().ToLowerInvariant();

        private static string ExtractBaseDownlinkId(string? downlinkMessageId)
        {
            string clean = (downlinkMessageId ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(clean)) return string.Empty;
            string stripped = RetrySuffixRegex().Replace(clean, string.Empty);
            return string.IsNullOrEmpty(stripped) ? clean : stripped;
        }

        private static EchoRowKey MakeRowKey(string normPlatform, string targetId, int shard, long localId) =>
            new(normPlatform, targetId.Trim().ToLowerInvariant(), shard, localId);

        private EchoTicket? FindTicketByIdLocked(long ticketId)
        {
            if (ticketId <= 0) return null;
            for (int i = 0; i < _tickets.Count; i++)
            {
                if (_tickets[i].Id == ticketId) return _tickets[i];
            }
            return null;
        }

        private void AddSuppressedRowLocked(string normPlatform, string targetId, int shard, long localId)
        {
            var key = MakeRowKey(normPlatform, targetId, shard, localId);
            if (_suppressedRows.Add(key))
            {
                _suppressedRowOrder.Enqueue(key);
                while (_suppressedRows.Count > MaxSuppressedRows && _suppressedRowOrder.TryDequeue(out var oldest))
                {
                    _suppressedRows.Remove(oldest);
                }
            }
        }

        private void PruneExpiredOrInactiveLocked(DateTimeOffset now)
        {
            for (int i = _tickets.Count - 1; i >= 0; i--)
            {
                var t = _tickets[i];
                if (t.State != StateActive || t.ExpiresUtc <= now)
                {
                    _tickets.RemoveAt(i);
                }
            }
        }
    }
}
