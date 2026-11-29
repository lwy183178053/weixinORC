using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Client.Models
{
    public sealed class AutoReplyExamplePayload
    {
        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("question_pattern")]
        public string QuestionPattern { get; set; } = string.Empty;

        [JsonPropertyName("answer_example")]
        public string AnswerExample { get; set; } = string.Empty;
    }

    public sealed class AutoReplyExampleItem : INotifyPropertyChanged
    {
        private bool _enabled = true;
        private string _category = string.Empty;
        private string _questionPattern = string.Empty;
        private string _answerExample = string.Empty;
        private bool _directMatch;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled != value)
                {
                    _enabled = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CardOpacity));
                }
            }
        }

        public string Category
        {
            get => _category;
            set
            {
                if (_category != value)
                {
                    _category = value ?? string.Empty;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(CategoryDisplay));
                }
            }
        }

        public string QuestionPattern
        {
            get => _questionPattern;
            set
            {
                if (_questionPattern != value)
                {
                    _questionPattern = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        public string AnswerExample
        {
            get => _answerExample;
            set
            {
                if (_answerExample != value)
                {
                    _answerExample = value ?? string.Empty;
                    OnPropertyChanged();
                }
            }
        }

        /// <summary>
        /// When true and the incoming message matches keywords in QuestionPattern,
        /// replies with AnswerExample directly without waiting for the LLM.
        /// When false (default), injects this pair as a high-priority few-shot example for AI.
        /// </summary>
        public bool DirectMatch
        {
            get => _directMatch;
            set
            {
                if (_directMatch != value)
                {
                    _directMatch = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(MatchModeLabel));
                }
            }
        }

        [JsonIgnore]
        public string CategoryDisplay => string.IsNullOrWhiteSpace(Category) ? "通用" : Category;

        [JsonIgnore]
        public string MatchModeLabel => DirectMatch ? "关键词直出" : "AI 参考示例";

        [JsonIgnore]
        public double CardOpacity => Enabled ? 1.0 : 0.56;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class AutoReplyConfigData
    {
        public bool GlobalEnabled { get; set; } = true;
        public bool AutoSendAfterPaste { get; set; } = true;
        public bool PreOpenGroupWhileGenerating { get; set; } = true;
        public bool ShowClickOverlay { get; set; } = true;
        public bool VerifyGroupTitleBeforePaste { get; set; } = true;
        public bool IgnoreAtAll { get; set; } = true;
        public bool PrefixMentionSender { get; set; } = true;
        public bool RestoreClipboardAfterSend { get; set; } = true;
        public bool SlowStableMode { get; set; } = false;
        public int CooldownSecondsPerGroup { get; set; } = 10;
        public int MaxMessageAgeSeconds { get; set; } = 180;
        public int MaxReplyChars { get; set; } = 1000;
        public string ExtraTriggerNames { get; set; } = string.Empty;
        public string CustomSystemPrompt { get; set; } =
            "你是智美公司专业、亲切的群内产品顾问与客服助理。简单寒暄自然简短回应；遇到产品特点、适用人群、项目流程、注意事项或专业问题时，结合群聊前后语境、群公告和参考话术有条理地详细讲透，让客户一次看明白。";
        public string FallbackReply { get; set; } = string.Empty;
        public string BlockedKeywords { get; set; } = "转账,汇款,验证码,密码,银行卡";
        public List<string> EnabledWeComGroupKeys { get; set; } = [];
        public List<AutoReplyExampleItem> Examples { get; set; } = [];
    }

    public sealed class ManagedAutoReplyGroupRow : INotifyPropertyChanged
    {
        private bool _isEnabled;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Platform { get; init; } = "wechat"; // "wechat" | "wecom"
        public string UniqueKey { get; init; } = string.Empty;
        public long WeChatGroupId { get; init; }
        public GroupDto? WeChatGroup { get; init; }
        public string WeComAccountId { get; init; } = string.Empty;
        public string WeComConversationId { get; init; } = string.Empty;
        public string CorpName { get; init; } = string.Empty;
        public string GroupName { get; init; } = string.Empty;
        public int MemberCount { get; init; }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusLabel)));
                }
            }
        }

        public bool IsWeCom => Platform == "wecom";
        public string PlatformTag => IsWeCom
            ? (string.IsNullOrWhiteSpace(CorpName) ? "企微" : $"企微 · {CorpName}")
            : "个人微信";
        public string Subtitle => MemberCount > 0 ? $"{MemberCount} 人" : (IsWeCom ? WeComConversationId : "微信群聊");
        public string StatusLabel => IsEnabled ? "已托管" : "未开启";

        public Brush PlatformBgBrush => (Brush)Application.Current.Resources[IsWeCom ? "InfoBgBrush" : "SuccessBgBrush"];
        public Brush PlatformFgBrush => (Brush)Application.Current.Resources[IsWeCom ? "InfoTextBrush" : "SuccessTextBrush"];

        public void NotifyVisualsChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlatformBgBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlatformFgBrush)));
        }
    }

    public sealed class AutoReplyExecutionRecord
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public string Platform { get; init; } = "wechat"; // "wechat" | "wecom"
        public string CorpName { get; init; } = string.Empty;
        public long GroupId { get; init; }
        public string GroupName { get; init; } = string.Empty;
        public string SenderName { get; init; } = string.Empty;
        public string TriggerMessage { get; init; } = string.Empty;
        public string GeneratedReply { get; init; } = string.Empty;
        public string MediaSummary { get; init; } = string.Empty;
        public string SourceMode { get; init; } = "Agent 回复";
        public string StatusLabel { get; init; } = "已发送";
        public bool IsSuccess { get; init; }
        public bool IsSkipped { get; init; }
        public string Detail { get; init; } = string.Empty;
        public long ElapsedMs { get; init; }

        public string TimeLabel => Timestamp.ToString("HH:mm:ss");
        public string PlatformLabel => Platform == "wecom"
            ? (string.IsNullOrWhiteSpace(CorpName) ? "企微" : $"企微·{CorpName}")
            : "个微";
        public string HeaderLine => $"{GroupName} · {SenderName}";
        public string MetaLine => ElapsedMs > 0 ? $"{SourceMode} · {ElapsedMs} ms" : SourceMode;
        public Visibility ReplyVisibility => string.IsNullOrWhiteSpace(GeneratedReply) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility MediaVisibility => string.IsNullOrWhiteSpace(MediaSummary) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DetailVisibility => string.IsNullOrWhiteSpace(Detail) ? Visibility.Collapsed : Visibility.Visible;

        public Brush PlatformBgBrush => (Brush)Application.Current.Resources[Platform == "wecom" ? "InfoBgBrush" : "SuccessBgBrush"];
        public Brush PlatformFgBrush => (Brush)Application.Current.Resources[Platform == "wecom" ? "InfoTextBrush" : "SuccessTextBrush"];

        public Brush StatusBgBrush => (Brush)Application.Current.Resources[
            IsSuccess ? "SuccessBgBrush" : (IsSkipped ? "WarningBgBrush" : "DangerBgBrush")];

        public Brush StatusFgBrush => (Brush)Application.Current.Resources[
            IsSuccess ? "SuccessTextBrush" : (IsSkipped ? "WarningTextBrush" : "DangerTextBrush")];
    }
}
