using System.Text;
using Client.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Client.Pages
{
    public sealed partial class ApiDocsPage : Page
    {
        private sealed record DocRow(string Col1, string Col2, string Col3);
        private sealed record DocCodeBlock(string Title, string Code);
        private sealed record DocSection(
            string Id,
            string Code,
            string Title,
            string Badge,
            string Summary,
            string[] Notes,
            string[] TableHeaders,
            DocRow[] Rows,
            DocCodeBlock[] CodeBlocks);

        private readonly List<DocSection> _allSections;
        private List<DocSection> _filteredSections = [];
        private string? _selectedSectionId;
        private bool _updatingToc;

        public ApiDocsPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Required;
            _allSections = BuildProtocolSections();
            Loaded += ApiDocsPage_Loaded;
            Unloaded += ApiDocsPage_Unloaded;
        }

        private void ApiDocsPage_Loaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
            AppServices.Settings.ThemeChanged += OnThemeChanged;
            if (TocListView.Items.Count == 0)
            {
                ApplySearchAndRebuildToc();
            }
        }

        private void ApiDocsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            AppServices.Settings.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(bool _) => DispatcherQueue.TryEnqueue(RenderSelectedOrFilteredCards);

        private void GoToConnectorButton_Click(object sender, RoutedEventArgs e) =>
            WorkbenchPage.Current?.SwitchSection("bridge");

        private void DocSearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
            ApplySearchAndRebuildToc();

        private void ApplySearchAndRebuildToc()
        {
            string q = DocSearchBox?.Text.Trim() ?? string.Empty;
            _filteredSections = string.IsNullOrEmpty(q)
                ? [.. _allSections]
                : _allSections.Where(s => MatchesQuery(s, q)).ToList();

            TocCountText.Text = string.IsNullOrEmpty(q)
                ? $"{_allSections.Count} 章"
                : $"命中 {_filteredSections.Count} 章";

            _updatingToc = true;
            try
            {
                TocListView.Items.Clear();

                // Add "全部章节" overview item at index 0
                TocListView.Items.Add(BuildTocItem("ALL", "全部", "查看全部协议章节", _filteredSections.Count));
                foreach (var sec in _filteredSections)
                {
                    TocListView.Items.Add(BuildTocItem(sec.Id, sec.Code, sec.Title, null));
                }

                int selectIdx = 0;
                if (!string.IsNullOrEmpty(_selectedSectionId) && _selectedSectionId != "ALL")
                {
                    int found = _filteredSections.FindIndex(s => s.Id == _selectedSectionId);
                    if (found >= 0) selectIdx = found + 1;
                }
                else if (string.IsNullOrEmpty(q) && _filteredSections.Count > 0 && string.IsNullOrEmpty(_selectedSectionId))
                {
                    selectIdx = 0;
                }

                TocListView.SelectedIndex = Math.Clamp(selectIdx, 0, Math.Max(0, TocListView.Items.Count - 1));
                _selectedSectionId = (TocListView.SelectedItem as FrameworkElement)?.Tag as string ?? "ALL";
            }
            finally
            {
                _updatingToc = false;
            }

            RenderSelectedOrFilteredCards();
        }

        private static bool MatchesQuery(DocSection s, string q)
        {
            if (s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Badge.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (s.Notes.Any(n => n.Contains(q, StringComparison.OrdinalIgnoreCase))) return true;
            if (s.Rows.Any(r =>
                r.Col1.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Col2.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Col3.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return s.CodeBlocks.Any(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Code.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        private static Grid BuildTocItem(string id, string code, string title, int? countBadge)
        {
            var grid = new Grid
            {
                Tag = id,
                Padding = new Thickness(9, 8, 9, 8),
                ColumnSpacing = 8
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = new Border
            {
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (Brush)Application.Current.Resources["BrandSoftBgBrush"],
                CornerRadius = new CornerRadius(4),
                Child = new TextBlock
                {
                    Text = code,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)Application.Current.Resources["BrandPrimaryBrush"]
                }
            };
            Grid.SetColumn(badge, 0);
            grid.Children.Add(badge);

            var label = new TextBlock
            {
                Text = countBadge.HasValue ? $"{title} ({countBadge.Value})" : title,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
            return grid;
        }

        private void TocListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingToc) return;
            _selectedSectionId = (TocListView.SelectedItem as FrameworkElement)?.Tag as string ?? "ALL";
            RenderSelectedOrFilteredCards();
            DocContentScroll.ChangeView(null, 0, null, disableAnimation: true);
        }

        private void RenderSelectedOrFilteredCards()
        {
            DocCardsHost.Children.Clear();

            var toShow = _selectedSectionId is null or "ALL"
                ? _filteredSections
                : _filteredSections.Where(s => s.Id == _selectedSectionId).ToList();

            if (toShow.Count == 0)
            {
                DocCardsHost.Children.Add(new Border
                {
                    Padding = new Thickness(24),
                    Background = (Brush)Application.Current.Resources["AppSurfaceBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["AppBorderBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Child = new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "未找到匹配的接口章节",
                                FontSize = 14,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                                HorizontalAlignment = HorizontalAlignment.Center
                            },
                            new TextBlock
                            {
                                Text = "请尝试搜索 ws、ping、message、contact_update、platform_event、2006 或 files/upload。",
                                FontSize = 12,
                                Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
                                HorizontalAlignment = HorizontalAlignment.Center,
                                TextWrapping = TextWrapping.Wrap
                            }
                        }
                    }
                });
                return;
            }

            foreach (var sec in toShow)
            {
                DocCardsHost.Children.Add(BuildSectionCard(sec));
            }
        }

        private Border BuildSectionCard(DocSection sec)
        {
            var res = Application.Current.Resources;
            var stack = new StackPanel { Spacing = 12 };

            // Header row
            var header = new Grid { ColumnSpacing = 10 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titlePanel.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                Background = (Brush)res["BrandSoftBgBrush"],
                CornerRadius = new CornerRadius(6),
                Child = new TextBlock
                {
                    Text = sec.Code,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)res["BrandPrimaryBrush"]
                }
            });
            titlePanel.Children.Add(new TextBlock
            {
                Text = sec.Title,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)res["TextPrimaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            titlePanel.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                Background = (Brush)res["AppInputBgBrush"],
                CornerRadius = new CornerRadius(6),
                Child = new TextBlock
                {
                    Text = sec.Badge,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)res["TextSecondaryBrush"]
                }
            });
            Grid.SetColumn(titlePanel, 0);
            header.Children.Add(titlePanel);

            var copySecBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                Content = "复制本节",
                FontSize = 11.5,
                Style = (Style)res["SecondaryOutlineButtonStyle"]
            };
            copySecBtn.Click += (_, _) =>
            {
                if (Win32WindowHelper.SetClipboardUnicodeText(FormatSectionMarkdown(sec)))
                {
                    WorkbenchPage.Current?.ShowToast($"✓ 已复制章节「{sec.Code} {sec.Title}」");
                }
            };
            Grid.SetColumn(copySecBtn, 1);
            header.Children.Add(copySecBtn);
            stack.Children.Add(header);

            stack.Children.Add(new TextBlock
            {
                Text = sec.Summary,
                FontSize = 12.5,
                Foreground = (Brush)res["TextSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19
            });

            // Structured Table
            if (sec.Rows.Length > 0 && sec.TableHeaders.Length == 3)
            {
                var tableBorder = new Border
                {
                    Background = (Brush)res["AppSurfaceAltBrush"],
                    BorderBrush = (Brush)res["AppBorderSubtleBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8)
                };
                var tableStack = new StackPanel();

                // Header row
                var th = new Grid
                {
                    Padding = new Thickness(12, 7, 12, 7),
                    Background = (Brush)res["AppInputBgBrush"],
                    ColumnSpacing = 12
                };
                th.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                th.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                th.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < 3; i++)
                {
                    var tb = new TextBlock
                    {
                        Text = sec.TableHeaders[i],
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)res["TextSecondaryBrush"]
                    };
                    Grid.SetColumn(tb, i);
                    th.Children.Add(tb);
                }
                tableStack.Children.Add(th);

                foreach (var row in sec.Rows)
                {
                    tableStack.Children.Add(new Border { Height = 1, Background = (Brush)res["AppBorderSubtleBrush"] });
                    var tr = new Grid { Padding = new Thickness(12, 7, 12, 7), ColumnSpacing = 12 };
                    tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
                    tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                    tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var c1 = new TextBlock
                    {
                        Text = row.Col1,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)res["BrandPrimaryBrush"],
                        IsTextSelectionEnabled = true,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var c2 = new TextBlock
                    {
                        Text = row.Col2,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11.5,
                        Foreground = (Brush)res["TextSecondaryBrush"],
                        IsTextSelectionEnabled = true,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var c3 = new TextBlock
                    {
                        Text = row.Col3,
                        FontSize = 12,
                        Foreground = (Brush)res["TextPrimaryBrush"],
                        IsTextSelectionEnabled = true,
                        TextWrapping = TextWrapping.Wrap
                    };
                    Grid.SetColumn(c1, 0);
                    Grid.SetColumn(c2, 1);
                    Grid.SetColumn(c3, 2);
                    tr.Children.Add(c1);
                    tr.Children.Add(c2);
                    tr.Children.Add(c3);
                    tableStack.Children.Add(tr);
                }

                tableBorder.Child = tableStack;
                stack.Children.Add(tableBorder);
            }

            // Bullet notes
            if (sec.Notes.Length > 0)
            {
                var notesPanel = new StackPanel { Spacing = 4 };
                foreach (string note in sec.Notes)
                {
                    notesPanel.Children.Add(new TextBlock
                    {
                        Text = $"• {note}",
                        FontSize = 12,
                        Foreground = (Brush)res["TextSecondaryBrush"],
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 18
                    });
                }
                stack.Children.Add(notesPanel);
            }

            // JSON / HTTP Code blocks with 1-click Copy
            foreach (var cb in sec.CodeBlocks)
            {
                var codeStack = new StackPanel { Spacing = 6 };
                var cbHead = new Grid();
                cbHead.Children.Add(new TextBlock
                {
                    Text = cb.Title,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)res["TextPrimaryBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                });
                var copyJsonBtn = new Button
                {
                    Height = 24,
                    Padding = new Thickness(8, 0, 8, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Content = "复制示例",
                    FontSize = 11,
                    Style = (Style)res["SecondaryOutlineButtonStyle"]
                };
                string codeText = cb.Code;
                string blockTitle = cb.Title;
                copyJsonBtn.Click += (_, _) =>
                {
                    if (Win32WindowHelper.SetClipboardUnicodeText(codeText))
                    {
                        WorkbenchPage.Current?.ShowToast($"✓ 已复制「{blockTitle}」");
                    }
                };
                cbHead.Children.Add(copyJsonBtn);
                codeStack.Children.Add(cbHead);

                codeStack.Children.Add(new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    Background = (Brush)res["AppInputBgBrush"],
                    BorderBrush = (Brush)res["AppBorderSubtleBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Child = new TextBlock
                    {
                        Text = cb.Code,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11.5,
                        Foreground = (Brush)res["TextPrimaryBrush"],
                        IsTextSelectionEnabled = true,
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                stack.Children.Add(codeStack);
            }

            return new Border
            {
                Padding = new Thickness(18, 16, 18, 16),
                Background = (Brush)res["AppSurfaceBrush"],
                BorderBrush = (Brush)res["AppBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Child = stack
            };
        }

        private void CopyAllMarkdownButton_Click(object sender, RoutedEventArgs e)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 智美 IM 连接器接口文档（WebSocket 直连版）");
            sb.AppendLine();
            foreach (var sec in _allSections)
            {
                sb.AppendLine(FormatSectionMarkdown(sec));
                sb.AppendLine("---");
                sb.AppendLine();
            }
            if (Win32WindowHelper.SetClipboardUnicodeText(sb.ToString()))
            {
                WorkbenchPage.Current?.ShowToast("✓ 已复制完整接口文档（Markdown 格式）");
            }
        }

        private static string FormatSectionMarkdown(DocSection sec)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"## {sec.Code} {sec.Title}（{sec.Badge}）");
            sb.AppendLine();
            sb.AppendLine(sec.Summary);
            sb.AppendLine();
            if (sec.Rows.Length > 0 && sec.TableHeaders.Length == 3)
            {
                sb.AppendLine($"| {sec.TableHeaders[0]} | {sec.TableHeaders[1]} | {sec.TableHeaders[2]} |");
                sb.AppendLine("| --- | --- | --- |");
                foreach (var r in sec.Rows)
                {
                    sb.AppendLine($"| `{r.Col1}` | {r.Col2} | {r.Col3} |");
                }
                sb.AppendLine();
            }
            foreach (var n in sec.Notes) sb.AppendLine($"- {n}");
            if (sec.Notes.Length > 0) sb.AppendLine();
            foreach (var cb in sec.CodeBlocks)
            {
                sb.AppendLine($"### {cb.Title}");
                sb.AppendLine("```json");
                sb.AppendLine(cb.Code);
                sb.AppendLine("```");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private static List<DocSection> BuildProtocolSections() =>
        [
            new(
                "overview", "01", "协议总览与双端能力矩阵", "架构总览",
                "本客户端直接内置智美 IM WebSocket 连接器：上行采集走微信/企微本地 SQLCipher 只读解密与 WAL 增量监听，下行投递统一经由 ImOutboundService 单互斥锁 OCR + Win32 RPA 管线执行。",
                [
                    "WebSocket 直连地址默认：wss://www.zhimeiai.net/api-im/platform/ws（公网 /api-im 前缀由网关转发至 /platform/ws）。",
                    "文件上传地址默认：https://www.zhimeiai.net/api-im/files/upload（multipart/form-data，单文件上限 10 MB）。",
                    "两级授权：机构预置 licence（org_preset.json）+ 账号 licence（config.json 的 connector_key），日志与导出文件自动脱敏。",
                    "个人微信 (wechat) 全能力：上下行均支持文本、图片、原生绿色语音条（虚拟声卡自动切麦灌流）、视频、文件与群 @，全部支持 WAL 落库确权与防回流去重。",
                    "企业微信 (wechat_work) 全能力：上下行支持文本、图片、文件、视频、群 @ 与多企业自动切换；因企微 PC 端无原生语音条按钮，下行音频自动降级为音频文件附件发送。"
                ],
                ["调用链路", "协议与路径", "核心用途"],
                [
                    new("连接器 → 智美 IM", "WSS /platform/ws", "连接认证、心跳保活、上行消息、联系人/群同步、平台事件、下行指令与发送回执"),
                    new("连接器 → 智美 IM", "POST /files/upload", "上行图片 / 语音 / 视频 / 文件转存 OSS，获取 file_url 写入上行 message.content"),
                    new("连接器 → OSS/CDN", "HTTP GET", "执行下行图片 / 语音 / 视频 / 文件发送前下载媒体至本地临时目录（自动识别 MIME 扩展名与大小校验）")
                ],
                []),

            new(
                "auth", "02", "WebSocket 认证与错误码", "WSS Query 鉴权",
                "客户端建立 WebSocket 连接时通过 URL Query 携带授权与账号标识参数，握手超时 15 秒。服务端校验通过后推送 auth_success，失败推送 auth_failed。",
                [
                    "错误码 2002 / 2003 / 2005 / 2006 / 2008 属于强拦截错误：客户端立即停止连接并弹窗提示，不再无限重连。",
                    "当检测到本机切换登录微信/企微账号时，连接器会主动断开旧会话并按新账号重新发起鉴权校验。"
                ],
                ["参数 / 错误码", "类型 / 级别", "说明与处置策略"],
                [
                    new("third_account_id", "int (必填)", "智美后台分配的第三方账号 ID"),
                    new("connector_key", "string (必填)", "账号 licence（后台生成并分配）"),
                    new("third_party_user_id", "string (必填)", "当前登录微信账号原生 ID：个微取 wx_id，企微取 user_id"),
                    new("platform", "string (必填)", "平台标识：wechat（个人微信）或 wechat_work（企业微信）"),
                    new("version / connector_type", "string (选填)", "连接器版本号与终端类型（windows）"),
                    new("connector_instance_id", "string (选填)", "本次运行实例 UUID，重连期间保持稳定"),
                    new("2002 / 2003 / 2005", "强拦截错误", "账号不存在或停用 / connector_key 无效 / 平台类型不匹配 → 停止并告警"),
                    new("2006 / 2007", "账号异常", "2006 当前微信与绑定账号不一致（强拦截）；2007 无法获取当前账号"),
                    new("2008 / 2305", "实例冲突/服务端", "2008 已被新实例替换或旧版本不可抢占；2305 服务端认证异常（可退避重连）")
                ],
                [
                    new("认证成功响应 (auth_success)",
"""
{
  "type": "auth_success",
  "message_id": "<服务端消息ID>",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "third_account_id": 1,
    "connector_id": "conn_1_<UUID>",
    "platform": "wechat",
    "message": "认证成功"
  }
}
"""),
                    new("认证失败响应 (auth_failed)",
"""
{
  "type": "auth_failed",
  "message_id": "<服务端消息ID>",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "reason": "连接器 Key 无效",
    "error_code": 2003
  }
}
""")
                ]),

            new(
                "envelope", "03", "通用信封与心跳保活", "Envelope & Ping/Pong",
                "连接器与智美 IM 服务端之间的全部业务帧均采用统一 JSON 信封结构，并通过 30 秒周期 ping/pong 与事件循环停顿检测维持长连接活性。",
                [
                    "重连退避策略：基础间隔 5 秒，指数退避上限 60 秒，附加 ±20% 抖动，网络波动无限重连。",
                    "PONG 存活超时 300 秒；若系统休眠导致事件循环停顿超过 90 秒，唤醒后立即重置连接。"
                ],
                ["字段 / 参数", "类型 / 默认值", "说明"],
                [
                    new("type", "string (必填)", "帧类型：ping / pong / message / contact_update / platform_event / message_connector_sent 等"),
                    new("message_id", "string (必填)", "帧唯一 ID；下行回执时使用 IM 消息主键"),
                    new("timestamp", "datetime (必填)", "ISO-8601 消息创建时间"),
                    new("connector_id", "string (选填)", "认证成功后分配的连接器 ID"),
                    new("third_account_id", "int (选填)", "第三方账号 ID"),
                    new("data", "object (必填)", "具体业务载荷"),
                    new("requires_ack", "bool (选填)", "是否需要服务端回执（上行 message 为 true）")
                ],
                [
                    new("心跳 ping 请求（连接器 → IM，每 30 秒）",
"""
{
  "type": "ping",
  "message_id": "msg_1730000000000",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "timestamp": 1730000000.123,
    "third_party_user_id": "<当前微信或企微账号ID>"
  }
}
"""),
                    new("心跳 pong 响应（双向）",
"""
{
  "type": "pong",
  "message_id": "msg_1730000000001",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "timestamp": 1730000000.456
  }
}
""")
                ]),

            new(
                "upstream", "04", "上行消息 (message)", "连接器 → IM",
                "检测到客户发来新消息或员工在手机/桌面端主动发出新消息时，连接器将消息封装为 type=message（requires_ack=true）推送至智美 IM；企微连接器启动时自动拉起 WeComSync 实时 WAL 监听。",
                [
                    "防历史洪泛：启动建连时锁定全部会话时间戳与连接基准时间，新增会话亦不会回放历史消息；自动过滤系统提示消息。",
                    "防下行回流重复：支持文本（自动忽略群 @ 前缀）及图片/语音/视频/文件类型的短期可消费指纹去重，避免本机下行消息回流。",
                    "多媒体自动转存：个微自动解密 .dat 图片、SILK→WAV 语音（带 duration）及本地视频/文件；企微自动等待缓存落盘并嗅探真实 MIME 上传 /files/upload。"
                ],
                ["data 字段", "类型", "说明"],
                [
                    new("external_id", "string (必填)", "私聊联系人 ID（wxid / user_id）或群聊 ID（xxx@chatroom / xxx@im.chatroom / R:xxx）"),
                    new("target_type", "string", "会话类型：person（私聊，默认）或 group（群聊）"),
                    new("content", "string (必填)", "文本内容，或媒体上传后的 file_url"),
                    new("content_type", "string", "text / image / file / audio / video"),
                    new("content_attributes", "object", "媒体扩展属性（file_url / filename / original_filename / file_size / file_category / mime_type / duration / original_msg_type）"),
                    new("message_id", "string", "第三方原始消息 ID，用于幂等去重与回执映射"),
                    new("sender_type", "string", "customer（客户/他人）或 user（当前登录账号本人）"),
                    new("sender_external_id", "string", "群聊内实际发言人原生 ID（私聊为 null）"),
                    new("contact_info", "object", "联系人快照：name / remark / notes / avatar_url / phone / gender"),
                    new("at_list", "string[]", "群消息被 @ 的成员原生 ID 列表")
                ],
                [
                    new("上行文本消息示例 (message)",
"""
{
  "type": "message",
  "message_id": "msg_1730000000000",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "external_id": "wxid_example",
    "target_type": "person",
    "content": "你好，请问怎么预约？",
    "content_type": "text",
    "message_id": "third_party_msg_123",
    "contact_info": {
      "name": "张女士",
      "remark": "张女士",
      "avatar_url": "https://example.com/avatar.jpg",
      "phone": "13800000000",
      "gender": 2
    },
    "timestamp": "2026-11-29T12:00:00",
    "sender_type": "customer",
    "sender_external_id": null,
    "at_list": [],
    "extra": {}
  },
  "requires_ack": true
}
"""),
                    new("服务端上行确认回执 (message_sent)",
"""
{
  "type": "message_sent",
  "data": {
    "original_message_id": "third_party_msg_123",
    "status": "sent"
  }
}
""")
                ]),

            new(
                "sync", "05", "联系人与群同步", "contact_update & 命令",
                "连接器在认证初始化、每 24 小时定时、人工点击「立即同步」或收到 IM 服务端下发的同步指令时，主动上报联系人与群组结构化快照。",
                [
                    "初始化同步顺序：账号资料同步 → 群列表同步 → 联系人同步。",
                    "支持的服务端命令：sync_account_profile、sync_contacts、sync_group_list、get_group_info、sync_group_members。"
                ],
                ["字段 / 命令", "类型", "说明"],
                [
                    new("external_id", "string (必填)", "联系人原生唯一 ID（个微 wxid / 企微 user_id）"),
                    new("name / remark_name", "string", "昵称/姓名 与 备注名"),
                    new("notes / phone / wechat", "string", "客户描述备注、手机号、微信号"),
                    new("avatar_url / gender", "string / int", "头像地址；性别 0 未知 / 1 男 / 2 女"),
                    new("additional_info", "object", "平台扩展资料（如企微 company、department、is_external）")
                ],
                [
                    new("联系人同步帧示例 (contact_update)",
"""
{
  "type": "contact_update",
  "message_id": "msg_1730000000000",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "external_id": "wxid_example",
    "name": "张女士",
    "remark_name": "张女士-VIP",
    "notes": "咨询项目方案",
    "avatar_url": "https://example.com/avatar.jpg",
    "phone": "13800000000",
    "wechat": "wechat_example",
    "gender": 2,
    "additional_info": {
      "company": "示例企业",
      "department": "市场部"
    }
  }
}
""")
                ]),

            new(
                "events", "06", "平台事件 (platform_event)", "状态与同步结果",
                "客户端进程就绪状态变化、账号登出、群成员变动以及同步命令执行结果，统一通过 type=platform_event 上报智美 IM。",
                [
                    "稳定状态下每 5 分钟补发一次 wechat_ready_changed；状态切换时立即上报。",
                    "若桌面锁屏或微信进程结束，统一转换为 wechat_ready_changed(ready=false) 并附带 reason。"
                ],
                ["event_type", "触发时机", "主要 extra 字段"],
                [
                    new("wechat_ready_changed", "健康巡检 / 锁屏 / 进程变化", "ready (bool)、reason (string)"),
                    new("logout", "账号退出登录", "无（同时暂停发送通道）"),
                    new("group_name_changed", "群名称变更", "chat_room_id、old_name、new_name"),
                    new("group_member_joined", "新成员进群", "chat_room_id、member_list"),
                    new("group_member_left", "成员退群", "chat_room_id、member_list"),
                    new("account_profile_sync_result", "响应 sync_account_profile", "success、profile、reason"),
                    new("group_list_sync_result", "响应 sync_group_list", "success、items[]"),
                    new("group_info_result", "响应 get_group_info", "group_external_id、item"),
                    new("group_members_sync_result", "响应 sync_group_members", "group_external_id、items[]、is_full_snapshot"),
                    new("group_member_names_result", "群成员昵称补查完成", "group_external_id、items[]")
                ],
                [
                    new("微信就绪状态上报示例 (platform_event)",
"""
{
  "type": "platform_event",
  "message_id": "msg_1730000000000",
  "timestamp": "2026-11-29T12:00:00",
  "data": {
    "event_type": "wechat_ready_changed",
    "wx_id": "wxid_self_account",
    "extra": {
      "ready": true,
      "reason": null
    }
  }
}
""")
                ]),

            new(
                "downlink", "07", "下行指令与发送回执", "IM → OCR → 回执",
                "服务端向连接器下发 type=message 下行指令后，本机通过单一串行网关 ImOutboundService 自动定位微信/企微窗口完成发送（自动匹配多企业与固定窗口归一化），并回传 message_connector_sent 或 message_connector_failed。",
                [
                    "单一全局 RPA 串行网关：下行发送、自动回复与工作台手发共享唯一锁，杜绝键鼠/剪贴板互踩；支持按 ESC 立即中止。",
                    "桌面状态与安全防呆：锁屏/RDP 断开或企微弹出扫码安全验证窗时自动暂停上报 ready=false；输入框存在未发草稿时自动跳过绝不覆盖。",
                    "个人微信 (wechat) 下行：支持文本（含群真 @）、图片/视频/文件（CF_HDROP 粘贴）与语音（content_type=audio/voice 时自动切默认麦→VB-CABLE 灌流→发送微信原生绿色语音条→还原原麦克风），全部支持 WAL 落库确权。",
                    "企业微信 (wechat_work) 下行：按绑定账号自动定位目标企业并支持多企业切换，支持文本（含群真 @）、图片/文件/视频（CF_HDROP 粘贴与粘贴像素校验重试）与 WAL 落库确权；因企微 PC 无原生语音条，audio 自动按音频文件附件发送。",
                    "本地全链路测试：可直接在「接口服务 → 模拟测试系统」一键启动本地模拟 IM 服务端，支持文字/一键生成测试图/一键生成测试音/现场录音测试完整上下行与回执。"
                ],
                ["回执类型 / 字段", "类型", "说明"],
                [
                    new("message_connector_sent", "下行成功回执", "status=sent，携带 original_message_id 与 timestamp"),
                    new("message_connector_failed", "下行失败回执", "status=failed，携带 error_message（如锁屏/草稿拦截/ESC 中止/未定位到会话）"),
                    new("original_message_id", "string (必填)", "IM 下行帧的 message_id（即服务端 im_messages.id），用于严格幂等去重")
                ],
                [
                    new("下行发送成功回执示例 (message_connector_sent)",
"""
{
  "type": "message_connector_sent",
  "message_id": "msg_1730000000009",
  "timestamp": "2026-11-29T12:00:05",
  "data": {
    "original_message_id": "12345",
    "status": "sent",
    "error_message": null,
    "timestamp": "2026-11-29T12:00:05"
  }
}
""")
                ]),

            new(
                "files", "08", "文件上传与远程媒体下载", "HTTP /files/upload",
                "上行图片/语音/文件统一通过 HTTP POST multipart/form-data 上传至智美 IM OSS 接口；下行媒体发送前由连接器通过 HTTP GET 下载至本地缓存。",
                [
                    "单文件默认大小上限 10 MB；超过限制服务端返回 HTTP 413。",
                    "上传成功后取 file_url 写入上行 message.content，并将 filename / file_size / file_category 写入 content_attributes。"
                ],
                ["接口 / 状态码", "方法 / 含义", "说明"],
                [
                    new("POST /files/upload", "multipart/form-data", "表单字段名 file（二进制内容），基准地址默认 https://www.zhimeiai.net/api-im"),
                    new("GET <file_url>", "下行媒体下载", "读取下行 content 或 content_attributes.file_url 下载至本地临时路径，发送完成后自动清理"),
                    new("HTTP 200", "上传成功", "返回 success=true、file_id、file_url、original_filename、file_size、file_category、mime_type"),
                    new("HTTP 400 / 413 / 500", "上传失败", "400 文件为空或读取失败；413 超出大小上限；500 OSS 上传异常")
                ],
                [
                    new("POST /files/upload 成功响应示例",
"""
{
  "success": true,
  "file_id": "f_987654321",
  "file_url": "https://example.com/imfiles/20261129_demo.jpg",
  "original_filename": "demo.jpg",
  "file_size": 48320,
  "file_category": "image",
  "mime_type": "image/jpeg",
  "upload_time": "2026-11-29T12:00:00"
}
""")
                ])
        ];
    }
}
