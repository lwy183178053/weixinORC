using System.Text;
using System.Text.RegularExpressions;
using Client.Models;

namespace Client.Services
{
    /// <summary>
    /// Pure, dependency-free OCR text normalization, strict/fuzzy chat title matching,
    /// same-row OCR box merging, and UI marker helpers shared across Personal WeChat,
    /// Enterprise WeCom, and outbound routing services.
    /// </summary>
    internal static partial class OcrTextMatcher
    {
        /// <summary>
        /// Returns true when <paramref name="raw"/> is an internal WeChat protocol ID
        /// (wxid_*, *@chatroom, *@im.chatroom, *@stranger) that cannot be searched directly in WeChat's UI.
        /// </summary>
        internal static bool IsUnsearchableRawWeChatId(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return true;
            string t = raw.Trim();
            return t.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) ||
                   t.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase) ||
                   t.EndsWith("@im.chatroom", StringComparison.OrdinalIgnoreCase) ||
                   t.EndsWith("@stranger", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasTrailingMemberCount(string? raw) =>
            !string.IsNullOrWhiteSpace(raw) && TrailingMemberCountRegex().IsMatch(raw.Trim());

        internal static bool HasTrailingEllipsis(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string stripped = TrailingMemberCountRegex().Replace(raw.Trim(), string.Empty).Trim();
            return stripped.EndsWith("...", StringComparison.Ordinal) ||
                   stripped.EndsWith("…", StringComparison.Ordinal) ||
                   stripped.EndsWith("..", StringComparison.Ordinal);
        }

        internal static bool HasWeComBadge(string? raw) =>
            !string.IsNullOrWhiteSpace(raw) && TrailingWeComBadgeRegex().IsMatch(raw.Trim());

        internal static bool IsSessionTimestamp(string? raw) =>
            !string.IsNullOrWhiteSpace(raw) &&
            (SessionTimestampRegex().IsMatch(raw.Trim()) || string.IsNullOrEmpty(StripTrailingSessionTimestamp(raw)));

        internal static string StripTrailingSessionTimestamp(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return TrailingSessionTimestampRegex().Replace(raw.Trim(), string.Empty).Trim();
        }

        internal static string StripSessionPreviewPrefix(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return LeadingSessionPreviewTagRegex().Replace(raw.Trim(), string.Empty).Trim();
        }

        internal static bool IsPureUnreadBadgeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return PureUnreadBadgeRegex().IsMatch(raw.Trim());
        }

        internal static bool LooksLikeGroupHeader(string? header, string? expectedTitle)
        {
            if (string.IsNullOrWhiteSpace(header)) return false;
            string cleanHeader = TrailingWeComBadgeRegex().Replace(header.Trim(), string.Empty).Trim();
            var headerMatch = TrailingMemberCountRegex().Match(cleanHeader);
            if (!headerMatch.Success) return false;

            string cleanExpected = TrailingWeComBadgeRegex().Replace((expectedTitle ?? string.Empty).Trim(), string.Empty).Trim();
            var expectedMatch = TrailingMemberCountRegex().Match(cleanExpected);
            if (!expectedMatch.Success) return true;

            return !string.Equals(headerMatch.Groups[1].Value, expectedMatch.Groups[1].Value, StringComparison.Ordinal);
        }

        internal static bool LooksLikeSessionPreviewLine(string rawText, string targetName)
        {
            string t = (rawText ?? string.Empty).Trim();
            string target = (targetName ?? string.Empty).Trim();
            if ((t.Contains('：') || t.Contains(':')) && !target.Contains('：') && !target.Contains(':')) return true;
            if ((t.Contains("[语音]", StringComparison.Ordinal) ||
                 t.Contains("[图片]", StringComparison.Ordinal) ||
                 t.Contains("[文件]", StringComparison.Ordinal) ||
                 t.Contains("[视频]", StringComparison.Ordinal) ||
                 t.Contains("[动画表情]", StringComparison.Ordinal) ||
                 t.Contains("我是\"", StringComparison.Ordinal) ||
                 t.Contains("我是“", StringComparison.Ordinal)) &&
                !target.Contains('[') && !target.Contains("我是", StringComparison.Ordinal))
            {
                return true;
            }
            if (t.StartsWith('@') && !target.StartsWith('@')) return true;
            return false;
        }

        /// <summary>
        /// Extracts the remark prefix before parentheses when dropdowns render "备注 (昵称)" or "备注（昵称）".
        /// </summary>
        internal static string ExtractRemarkPrefix(string raw)
        {
            string clean = (raw ?? string.Empty).Trim();
            int parenIdx = clean.IndexOfAny(['(', '（']);
            return parenIdx > 0 ? clean[..parenIdx].Trim() : clean;
        }

        internal static string NormalizeCorpName(string? raw) =>
            new string((raw ?? string.Empty).Trim()
                .Where(c => !char.IsWhiteSpace(c) && c != '✓' && c != '✔')
                .ToArray())
            .ToLowerInvariant();

        /// <summary>
        /// Strips trailing member counts "(6)", WeCom external badges "@某某公司 / 外部 / 企业微信",
        /// and whitespace/middle-dot characters for canonical title comparison.
        /// </summary>
        internal static string NormalizeChatTitle(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = TrailingMemberCountRegex().Replace(raw.Trim(), string.Empty);
            s = TrailingWeComBadgeRegex().Replace(s, string.Empty);
            s = TrailingMemberCountRegex().Replace(s.Trim(), string.Empty);
            var chars = s.Where(c => !char.IsWhiteSpace(c) && c != '\u2005' && c != '·').ToArray();
            return new string(chars).ToLowerInvariant();
        }

        /// <summary>
        /// Normalizes a chat title and strips emojis/punctuation so OCR-dropped emojis (e.g. "🌹热爱生活💻" -> "热爱生活")
        /// compare identically while preserving every Chinese/Latin/digit character in exact sequence.
        /// Falls back to <see cref="NormalizeChatTitle"/> if a title consists purely of symbols/emojis.
        /// </summary>
        internal static string ExtractTitleCore(string? raw)
        {
            string norm = NormalizeChatTitle(raw);
            if (string.IsNullOrEmpty(norm)) return string.Empty;
            var sb = new StringBuilder(norm.Length);
            foreach (var rune in norm.EnumerateRunes())
            {
                if (Rune.IsLetterOrDigit(rune))
                {
                    sb.Append(rune.ToString());
                }
            }
            return sb.Length > 0 ? sb.ToString() : norm;
        }

        /// <summary>
        /// High-precision chat title matcher for WeChat &amp; WeCom header bars, search dropdowns, and session lists:
        /// - Exact normalized/core match -> 1.00 (handles "测试用群" vs "测试用群 (6)", "🌹热爱生活💻" vs "热爱生活")
        /// - Truncated long-title prefix ("超长群名称..." vs "超长群名称2026") -> 0.85..0.95
        /// - Rejects arbitrary substring hits inside chat sentences ("我是测试用群的Apple" vs "测试用群" -> 0.0)
        /// - Rejects distinct short names missing/adding whole characters ("测试群" vs "测试用群" -> &lt;= 0.45)
        /// - Tolerates 1 trailing ASCII/icon artifact after pure-CJK names ("文羽o" vs "文羽" -> 0.85)
        /// - Tolerates minor single-character OCR misreads on equal-length 4+ char titles ("测试用洋" vs "测试用群" -> 0.75).
        /// </summary>
        internal static double ComputeStrictChatTitleSimilarity(string targetRaw, string candidateRaw)
        {
            string t = ExtractTitleCore(targetRaw);
            string c = ExtractTitleCore(candidateRaw);
            if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(c)) return 0;
            if (t == c) return 1.0;

            bool candTruncated = HasTrailingEllipsis(candidateRaw);
            if (candTruncated && c.Length >= 3 && t.StartsWith(c, StringComparison.Ordinal))
            {
                return 0.86 + 0.10 * ((double)c.Length / Math.Max(1, t.Length));
            }

            // Long unnamed / multi-member group titles that WeChat truncates without OCR catching the ellipsis
            if (t.Length >= 8 && c.Length >= 5 && t.StartsWith(c, StringComparison.Ordinal))
            {
                return 0.82 + 0.12 * ((double)c.Length / t.Length);
            }

            int minLen = Math.Min(t.Length, c.Length);
            int maxLen = Math.Max(t.Length, c.Length);
            double lenRatio = (double)minLen / maxLen;

            // Reject chat sentences or wildly different lengths (e.g. "我是测试用群的apple" len 12 vs "测试用群" len 4)
            if (lenRatio < 0.65) return 0;

            int dist = ComputeLevenshteinDistance(t, c);

            // Short titles (<= 5 chars, e.g. "测试用群" vs "测试群", "Apple" vs "App", "a" vs "ab"):
            // NEVER let a missing/extra Chinese character pass as a match; allow:
            // - 1 trailing stray ASCII/icon char after a pure-CJK name (e.g. "文羽o" from adjacent mute/badge icon -> 0.85)
            // - at most 1 substitution OCR typo on 4..5 char equal-length names (e.g. "测试用洋" vs "测试用群" -> 0.75)
            if (maxLen <= 5)
            {
                if (c.Length == t.Length + 1 &&
                    c.StartsWith(t, StringComparison.Ordinal) &&
                    t.Length >= 2 &&
                    t.All(ch => ch > 127) &&
                    c[^1] <= 127)
                {
                    return 0.85;
                }
                if (t.Length != c.Length)
                {
                    return Math.Min(0.45, 1.0 - (double)dist / maxLen);
                }
                if (maxLen >= 4 && dist == 1)
                {
                    return 0.75;
                }
                return 0;
            }

            double editSim = 1.0 - (double)dist / maxLen;
            if (editSim >= 0.72)
            {
                return editSim;
            }

            return editSim * lenRatio;
        }

        /// <summary>
        /// High-precision similarity matcher for WeChat IDs / ASCII aliases (e.g. "lwy3180615598" vs OCR
        /// "Iwy3180615598", "1wy3180615598", "Ilwy3180615598", "hwy3180615598"):
        /// normalizes common sans-serif OCR confusables (<c>l/I/1</c> and <c>O/0</c>) before Levenshtein scoring.
        /// </summary>
        internal static double ComputeWeChatIdSimilarity(string targetId, string candidateRaw)
        {
            static string NormId(string raw)
            {
                var sb = new StringBuilder(raw.Length);
                foreach (char ch in raw)
                {
                    if (!char.IsLetterOrDigit(ch) && ch != '_' && ch != '-') continue;
                    char lower = char.ToLowerInvariant(ch);
                    if (lower is 'l' or 'i' or '1') sb.Append('1');
                    else if (lower is 'o' or '0') sb.Append('0');
                    else sb.Append(lower);
                }
                return sb.ToString();
            }

            string t = NormId((targetId ?? string.Empty).Trim());
            string c = NormId((candidateRaw ?? string.Empty).Trim());
            if (t.Length < 4 || c.Length < 4) return 0;
            if (t == c) return 1.0;

            int minLen = Math.Min(t.Length, c.Length);
            int maxLen = Math.Max(t.Length, c.Length);
            if ((double)minLen / maxLen < 0.72) return 0;

            int dist = ComputeLevenshteinDistance(t, c);
            return Math.Max(0, 1.0 - (double)dist / maxLen);
        }

        /// <summary>
        /// Relaxed substring + character-F1 similarity for secondary UI pickers where labels may be abbreviated
        /// or appended with metadata (e.g. WeCom enterprise switcher menu, group @mention candidate popups).
        /// Never use this for final chat header verification — use <see cref="ComputeStrictChatTitleSimilarity"/>.
        /// </summary>
        internal static double ComputeFuzzyTokenSimilarity(string targetNorm, string candidateNorm)
        {
            if (string.IsNullOrEmpty(targetNorm) || string.IsNullOrEmpty(candidateNorm)) return 0;
            if (targetNorm == candidateNorm) return 1.0;
            if (candidateNorm.Contains(targetNorm, StringComparison.Ordinal))
            {
                return 0.88 + 0.11 * ((double)targetNorm.Length / candidateNorm.Length);
            }
            if (targetNorm.Contains(candidateNorm, StringComparison.Ordinal) && candidateNorm.Length >= 2)
            {
                return 0.75 + 0.15 * ((double)candidateNorm.Length / targetNorm.Length);
            }

            var tSet = new HashSet<char>(targetNorm);
            var cSet = new HashSet<char>(candidateNorm);
            int inter = tSet.Count(cSet.Contains);
            if (inter == 0) return 0;
            double recall = (double)inter / tSet.Count;
            double precision = (double)inter / cSet.Count;
            return 2.0 * recall * precision / (recall + precision);
        }

        internal static int ComputeLevenshteinDistance(string a, string b)
        {
            int n = a.Length;
            int m = b.Length;
            if (n == 0) return m;
            if (m == 0) return n;

            var prev = new int[m + 1];
            var curr = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;

            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                char ac = a[i - 1];
                for (int j = 1; j <= m; j++)
                {
                    int cost = ac == b[j - 1] ? 0 : 1;
                    int del = prev[j] + 1;
                    int ins = curr[j - 1] + 1;
                    int sub = prev[j - 1] + cost;
                    curr[j] = Math.Min(Math.Min(del, ins), sub);
                }
                (prev, curr) = (curr, prev);
            }
            return prev[m];
        }

        /// <summary>
        /// Builds clean fallback search keywords for WeChat's search box when an original chat/group title
        /// contains emojis, multiple/special Unicode spaces (\u3000, \u2005, \u00A0), or bracketed annotations
        /// (e.g. "🌹热爱生活💻" -> ["热爱生活"], "大数据25　刘德康" -> ["大数据25 刘德康", "大数据25"],
        /// "（无导师版）田师傅小徒弟" -> ["田师傅小徒弟"]).
        /// Always paired with strict full-title verification so loosened search input can NEVER open the wrong chat.
        /// </summary>
        internal static List<string> BuildSearchFallbackKeywords(string? rawTitle)
        {
            var results = new List<string>(2);
            string orig = (rawTitle ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(orig)) return results;

            // 1. Strip emojis & control/zero-width chars, normalize all weird/multiple spaces to a single ASCII space
            var cleanedSb = new StringBuilder(orig.Length);
            bool prevSpace = false;
            foreach (var rune in orig.EnumerateRunes())
            {
                if (Rune.IsWhiteSpace(rune) || rune.Value is 0x2005 or 0x200B or 0xFEFF or 0x00A0 or 0x3000)
                {
                    if (!prevSpace && cleanedSb.Length > 0)
                    {
                        cleanedSb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                if (Rune.IsLetterOrDigit(rune) ||
                    rune.Value is '(' or ')' or '（' or '）' or '-' or '_' or '·' or '.')
                {
                    cleanedSb.Append(rune.ToString());
                    prevSpace = false;
                }
            }
            string cleaned = cleanedSb.ToString().Trim();
            if (cleaned.Length >= 2 &&
                !string.Equals(cleaned, orig, StringComparison.OrdinalIgnoreCase) &&
                !IsUnsearchableRawWeChatId(cleaned))
            {
                results.Add(cleaned);
            }

            // 2. Extract the longest clean alphanumeric/CJK segment outside spaces/brackets
            //    (handles WeChat FTS quirks on "大数据25  刘德康" or "（无导师版）田师傅小徒弟")
            var segments = new List<string>();
            var segSb = new StringBuilder();
            foreach (var rune in orig.EnumerateRunes())
            {
                if (Rune.IsLetterOrDigit(rune))
                {
                    segSb.Append(rune.ToString());
                }
                else if (segSb.Length > 0)
                {
                    segments.Add(segSb.ToString());
                    segSb.Clear();
                }
            }
            if (segSb.Length > 0) segments.Add(segSb.ToString());

            string? bestSeg = segments
                .Where(s => s.Length >= 2 && !IsUnsearchableRawWeChatId(s))
                .OrderByDescending(s => s.Length)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(bestSeg) &&
                !string.Equals(bestSeg, orig, StringComparison.OrdinalIgnoreCase) &&
                !results.Any(r => string.Equals(r, bestSeg, StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(bestSeg);
            }

            return results;
        }

        /// <summary>
        /// Merges horizontally adjacent OCR boxes that belong to the same visual text row
        /// (e.g. "测试用群" + "(6)", "大数据25" + "刘德康", "张三" + "@微信") so both header verification
        /// and dropdown/session-list matching evaluate the complete spaced title.
        /// Gap tolerance scales automatically with box font height (supports 100%~200% DPI and multi-space names).
        /// Input boxes should already be ordered by Y then X.
        /// </summary>
        internal static List<(string Text, PixelRect Bounds)> MergeSameRowFragments(
            IReadOnlyList<OcrLineResult> orderedBoxes,
            double maxHorizontalGap = 32.0,
            double fontHeightGapMultiplier = 1.8)
        {
            var merged = new List<(string Text, PixelRect Bounds)>(orderedBoxes.Count);
            foreach (var box in orderedBoxes)
            {
                double boxCy = box.Bounds.Y + box.Bounds.Height * 0.5;
                int mergeIdx = -1;
                for (int i = 0; i < merged.Count; i++)
                {
                    var cur = merged[i];
                    double curCy = cur.Bounds.Y + cur.Bounds.Height * 0.5;
                    double gap = box.Bounds.X - (cur.Bounds.X + cur.Bounds.Width);
                    double refH = Math.Max(cur.Bounds.Height, box.Bounds.Height);
                    double dynamicMaxGap = Math.Max(maxHorizontalGap, refH * fontHeightGapMultiplier);
                    if (Math.Abs(boxCy - curCy) <= Math.Max(10.0, refH * 0.6) &&
                        gap >= -8 && gap <= dynamicMaxGap)
                    {
                        mergeIdx = i;
                        break;
                    }
                }

                if (mergeIdx >= 0)
                {
                    var prev = merged[mergeIdx];
                    double nx = Math.Min(prev.Bounds.X, box.Bounds.X);
                    double ny = Math.Min(prev.Bounds.Y, box.Bounds.Y);
                    double nr = Math.Max(prev.Bounds.X + prev.Bounds.Width, box.Bounds.X + box.Bounds.Width);
                    double nb = Math.Max(prev.Bounds.Y + prev.Bounds.Height, box.Bounds.Y + box.Bounds.Height);
                    merged[mergeIdx] = (
                        $"{prev.Text} {box.Text.Trim()}".Trim(),
                        new PixelRect(nx, ny, nr - nx, nb - ny));
                }
                else
                {
                    merged.Add((box.Text.Trim(), box.Bounds));
                }
            }
            return merged;
        }

        /// <summary>
        /// Prepends plain-text group @mention prefixes (e.g. <c>"@文羽 "</c>, <c>"@所有人 "</c>) to <paramref name="bodyText"/>
        /// so the entire reply can be pasted atomically in one Ctrl+V without triggering WeChat/WeCom's fragile @ popup.
        /// Automatically deduplicates names and avoids double-prefixing when <paramref name="bodyText"/> already starts with <c>@Name</c>.
        /// </summary>
        internal static string PrependAtMentionText(string? bodyText, IReadOnlyList<string>? atDisplayNames)
        {
            string body = (bodyText ?? string.Empty).Trim();
            if (atDisplayNames is null || atDisplayNames.Count == 0)
            {
                return body;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var prefixes = new List<string>(atDisplayNames.Count);
            foreach (string raw in atDisplayNames)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;

                string label = trimmed.Equals("notify@all", StringComparison.OrdinalIgnoreCase)
                    ? "所有人"
                    : trimmed.TrimStart('@', '＠').Trim();
                if (string.IsNullOrWhiteSpace(label)) continue;
                if (!seen.Add(label)) continue;

                string token = "@" + label;
                // Avoid duplicating "@文羽 @文羽 ..." if the reply text already opens with this mention
                if (body.StartsWith(token, StringComparison.OrdinalIgnoreCase) &&
                    (body.Length == token.Length || char.IsWhiteSpace(body[token.Length]) || body[token.Length] is ',' or '，' or ':' or '：'))
                {
                    continue;
                }

                prefixes.Add(token);
            }

            if (prefixes.Count == 0)
            {
                return body;
            }

            string prefixStr = string.Join(" ", prefixes);
            return string.IsNullOrEmpty(body) ? prefixStr : $"{prefixStr} {body}";
        }

        /// <summary>
        /// Builds space-free, BMP-safe search tokens to type right after '@' so WeChat 4.x / WeCom 5.x's
        /// floating @-candidate popup stays open and filters cleanly to the target member.
        /// Never emits ASCII spaces inside a search token (typing space in WeChat terminates @-search).
        /// </summary>
        internal static List<string> BuildAtPopupSearchTokens(
            string? publicLabel,
            IReadOnlyList<string>? alternatePopupNames = null)
        {
            var tokens = new List<string>(4);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            static string StripNonBmpForTyping(string raw)
            {
                var sb = new StringBuilder(raw.Length);
                foreach (var rune in raw.EnumerateRunes())
                {
                    if (rune.IsBmp && !char.IsControl((char)rune.Value))
                    {
                        sb.Append((char)rune.Value);
                    }
                }
                return sb.ToString().Trim();
            }

            void AddFromRaw(string? raw, bool preferTrailingPartFirst)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string trimmed = raw.Trim();
                if (trimmed.Equals("notify@all", StringComparison.OrdinalIgnoreCase))
                {
                    if (seen.Add("所有人")) tokens.Add("所有人");
                    return;
                }

                trimmed = trimmed.TrimStart('@', '＠').Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) return;

                string bmp = StripNonBmpForTyping(trimmed);
                if (string.IsNullOrWhiteSpace(bmp)) return;

                string[] parts = bmp.Split([' ', '\t', '\u3000', '\u2005', '\u00A0'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) return;

                void Push(string part)
                {
                    string clean = part.Trim();
                    if (string.IsNullOrEmpty(clean)) return;
                    if (clean.Length > 16) clean = clean[..16];
                    if (seen.Add(clean)) tokens.Add(clean);
                }

                if (parts.Length == 1)
                {
                    Push(parts[0]);
                    return;
                }

                // Multi-word names (e.g. "大数据25 刘德康"): avoid spaces because space cancels WeChat's @ popup.
                if (preferTrailingPartFirst)
                {
                    if (parts[^1].Length >= 2) Push(parts[^1]);
                    Push(parts[0]);
                }
                else
                {
                    string longest = parts.OrderByDescending(p => p.Length).First();
                    Push(longest);
                    if (!string.Equals(parts[^1], longest, StringComparison.OrdinalIgnoreCase) && parts[^1].Length >= 2)
                    {
                        Push(parts[^1]);
                    }
                    if (!string.Equals(parts[0], longest, StringComparison.OrdinalIgnoreCase))
                    {
                        Push(parts[0]);
                    }
                }
            }

            AddFromRaw(publicLabel, preferTrailingPartFirst: false);
            if (alternatePopupNames is not null)
            {
                foreach (string alt in alternatePopupNames)
                {
                    AddFromRaw(alt, preferTrailingPartFirst: true);
                }
            }

            return tokens;
        }

        /// <summary>
        /// Strips leading duplicate "@name " / "＠name\u2005" prefixes from <paramref name="bodyText"/>
        /// when those mentions are already inserted via real '@' popup + Enter confirmation.
        /// </summary>
        internal static string StripLeadingAtMentionText(
            string? bodyText,
            IReadOnlyList<string>? atDisplayNames,
            IReadOnlyList<string>? alternateDisplayNames = null)
        {
            string remaining = (bodyText ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(remaining)) return string.Empty;

            var labels = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddLabel(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string t = raw.Trim();
                string label = t.Equals("notify@all", StringComparison.OrdinalIgnoreCase)
                    ? "所有人"
                    : t.TrimStart('@', '＠').Trim();
                if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                {
                    labels.Add(label);
                }
            }

            if (atDisplayNames is not null)
            {
                foreach (string n in atDisplayNames) AddLabel(n);
            }
            if (alternateDisplayNames is not null)
            {
                foreach (string n in alternateDisplayNames) AddLabel(n);
            }
            if (labels.Count == 0) return remaining;

            // Match longest labels first so "@张三丰" strips before "@张三"
            labels.Sort((a, b) => b.Length.CompareTo(a.Length));

            bool strippedAny = true;
            while (strippedAny && remaining.Length > 0 && (remaining[0] == '@' || remaining[0] == '＠'))
            {
                strippedAny = false;
                foreach (string label in labels)
                {
                    if (remaining.Length >= 1 + label.Length &&
                        remaining.AsSpan(1, label.Length).Equals(label.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        int afterIdx = 1 + label.Length;
                        if (afterIdx == remaining.Length ||
                            char.IsWhiteSpace(remaining[afterIdx]) ||
                            remaining[afterIdx] is '\u2005' or ',' or '，' or ':' or '：')
                        {
                            remaining = remaining[afterIdx..].TrimStart(' ', '\t', '\u2005', '\u00A0');
                            strippedAny = true;
                            break;
                        }
                    }
                }
            }

            return remaining.Trim();
        }

        /// <summary>
        /// Extracts leading inline "@member" mentions from a manually typed group message when explicit
        /// AtTargets were not supplied, strictly matching actual group members (or "@所有人").
        /// </summary>
        internal static (List<(string PublicName, List<string> AlternateNames)> Mentions, string RemainingBody)
            TryExtractInlineLeadingAtMentions(
                string? rawText,
                IReadOnlyList<(string PublicName, IReadOnlyList<string> MatchAliases)> groupMembers)
        {
            string remaining = (rawText ?? string.Empty).Trim();
            var mentions = new List<(string PublicName, List<string> AlternateNames)>();
            if (string.IsNullOrEmpty(remaining) || (remaining[0] != '@' && remaining[0] != '＠'))
            {
                return (mentions, remaining);
            }

            var lookup = new List<(string Alias, string PublicName, List<string> AllAliases)>();
            lookup.Add(("所有人", "notify@all", ["所有人"]));
            if (groupMembers is not null)
            {
                foreach (var (pub, aliases) in groupMembers)
                {
                    if (string.IsNullOrWhiteSpace(pub)) continue;
                    var all = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (seen.Add(pub.Trim())) all.Add(pub.Trim());
                    if (aliases is not null)
                    {
                        foreach (string a in aliases)
                        {
                            if (!string.IsNullOrWhiteSpace(a) && seen.Add(a.Trim())) all.Add(a.Trim());
                        }
                    }
                    foreach (string a in all)
                    {
                        lookup.Add((a, pub.Trim(), all));
                    }
                }
            }

            lookup.Sort((a, b) => b.Alias.Length.CompareTo(a.Alias.Length));

            var addedPublic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool matched = true;
            while (matched && remaining.Length > 0 && (remaining[0] == '@' || remaining[0] == '＠'))
            {
                matched = false;
                foreach (var entry in lookup)
                {
                    string alias = entry.Alias;
                    if (remaining.Length >= 1 + alias.Length &&
                        remaining.AsSpan(1, alias.Length).Equals(alias.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        int afterIdx = 1 + alias.Length;
                        if (afterIdx == remaining.Length ||
                            char.IsWhiteSpace(remaining[afterIdx]) ||
                            remaining[afterIdx] is '\u2005' or ',' or '，' or ':' or '：')
                        {
                            if (addedPublic.Add(entry.PublicName))
                            {
                                mentions.Add((entry.PublicName, entry.AllAliases));
                            }
                            remaining = remaining[afterIdx..].TrimStart(' ', '\t', '\u2005', '\u00A0');
                            matched = true;
                            break;
                        }
                    }
                }
            }

            return (mentions, remaining.Trim());
        }

        private static readonly HashSet<string> BlockedWeComNonChatCores = new(StringComparer.OrdinalIgnoreCase)
        {
            "文件传输助手",
            "企业微信团队",
            "企微团队",
            "微信团队",
            "企微助手",
            "审批",
            "打卡",
            "汇报",
            "微盘",
            "微文档",
            "收集表",
            "企业邮",
            "应用提醒",
            "应用通知",
            "系统通知",
            "系统消息",
            "服务通知",
            "安全通知",
            "登录操作通知",
            "安全中心",
            "日程通知",
            "会议通知",
            "公告",
            "微信客服",
            "企业微信客服"
        };

        internal static bool IsWeComGroupFilterButtonText(string? raw, string expectedLabel)
        {
            if (string.IsNullOrWhiteSpace(raw) || string.IsNullOrWhiteSpace(expectedLabel))
            {
                return false;
            }

            string expected = new string(expectedLabel.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (expected.Length == 0) return false;

            string compact = new string(raw.Trim()
                .Where(c => !char.IsWhiteSpace(c) && c is not ('·' or '•' or '∙' or '⋅'))
                .ToArray());
            if (string.Equals(compact, expected, StringComparison.Ordinal))
            {
                return true;
            }

            if (!compact.StartsWith(expected, StringComparison.Ordinal))
            {
                return false;
            }

            string suffix = compact[expected.Length..];
            if (string.IsNullOrEmpty(suffix))
            {
                return true;
            }

            if (string.Equals(expected, "未读", StringComparison.Ordinal))
            {
                return WeComFilterBadgeSuffixRegex().IsMatch(suffix);
            }

            return false;
        }

        internal static string ExtractWeComNormalizedCore(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            for (int pass = 0; pass < 2; pass++)
            {
                s = WeComOfficialSuffixRegex().Replace(s, string.Empty).Trim();
                s = TrailingWeComBadgeRegex().Replace(s, string.Empty).Trim();
            }
            return ExtractTitleCore(s);
        }

        internal static bool IsBlockedWeComNonChatTitle(string? raw)
        {
            string core = ExtractWeComNormalizedCore(raw);
            return !string.IsNullOrEmpty(core) && BlockedWeComNonChatCores.Contains(core);
        }

        /// <summary>
        /// Finds the bottom-right「发送」/「Send」button line in a composer-corner OCR capture.
        /// </summary>
        internal static OcrLineResult? LocateSendButtonInRoi(OcrRecognitionResult bottomRightOcr)
        {
            static bool IsCompactSendButton(string text)
            {
                string t = text.Trim();
                if (t.Equals("发送", StringComparison.Ordinal) ||
                    t.Equals("发送(S)", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("发送（S）", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("Send", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return t.Length <= 8 && t.Contains("发送", StringComparison.Ordinal);
            }

            return bottomRightOcr.Lines
                .Where(l =>
                {
                    string t = l.Text.Trim();
                    return t.Equals("发送", StringComparison.Ordinal) ||
                           t.Equals("Send", StringComparison.OrdinalIgnoreCase) ||
                           t.Contains("发送", StringComparison.Ordinal);
                })
                .OrderByDescending(l => IsCompactSendButton(l.Text))
                .ThenByDescending(l => l.Bounds.Y)
                .ThenByDescending(l => l.Bounds.X)
                .FirstOrDefault();
        }

        [GeneratedRegex(@"\s*[（(\[]\s*(\d+)\s*[)）\]]?(?:\s*(?:[^\p{L}\p{N}\s]{1,2}|[A-Za-z]))?\s*$")]
        private static partial Regex TrailingMemberCountRegex();

        [GeneratedRegex(@"(\s*@[^\s()（）]{1,24}|\s*(企业微信|外部群?|企微|全员|部门|内部群|客户群))+$")]
        private static partial Regex TrailingWeComBadgeRegex();

        [GeneratedRegex(@"^[（(\[]?\d{1,3}\+?[)）\]]?$")]
        private static partial Regex WeComFilterBadgeSuffixRegex();

        [GeneratedRegex(@"\s*[（(]\s*(?:[^()（）]{0,12}(?:官方|official|系统|应用|通知|服务|机器人|bot)[^()（）]{0,12})\s*[)）]\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex WeComOfficialSuffixRegex();

        [GeneratedRegex(@"^(\d{1,2}[:/]\d{2}|昨天|前天|星期.|周[一二三四五六日天]|刚刚)$")]
        private static partial Regex SessionTimestampRegex();

        [GeneratedRegex(@"(?:(?:\s+|(?<=^))(?:昨天|前天|星期[一二三四五六日天]|周[一二三四五六日天]|刚刚)(?:\s+\d{1,2}:\d{2})?|\s*(?:上午|下午|凌晨|晚上|中午)\s*\d{1,2}:\d{2}|\s*\d{2,4}/\d{1,2}/\d{1,2}|\s*\d{1,2}/\d{1,2}|\s*\d{1,2}:\d{2}|\s*(?:昨天|前天|星期[一二三四五六日天])(?:\s+\d{1,2}:\d{2})?)+\s*$")]
        private static partial Regex TrailingSessionTimestampRegex();

        [GeneratedRegex(@"^(?:\s*[\[\【](?:\d+\+?条|有人@我|草稿|置顶|消息免打扰|动画表情|有新消息|未读)[\]\】]\s*)+")]
        private static partial Regex LeadingSessionPreviewTagRegex();

        [GeneratedRegex(@"^(?:\d{1,3}\+?|\.\.\.|…)$")]
        private static partial Regex PureUnreadBadgeRegex();
    }
}
