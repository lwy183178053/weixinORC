package agent

import (
	"context"
	"encoding/json"
	"encoding/xml"
	"fmt"
	"html"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"time"
)

// WebSearchResult represents one normalized search hit returned to the Agent LLM or Web Console.
type WebSearchResult struct {
	Title   string `json:"title"`
	Snippet string `json:"snippet"`
	URL     string `json:"url,omitempty"`
}

var (
	webSearchClient = &http.Client{
		Timeout: 5 * time.Second,
		Transport: &http.Transport{
			Proxy:                 http.ProxyFromEnvironment,
			MaxIdleConns:          16,
			MaxIdleConnsPerHost:   8,
			IdleConnTimeout:       60 * time.Second,
			TLSHandshakeTimeout:   4 * time.Second,
			ResponseHeaderTimeout: 4 * time.Second,
		},
	}

	// Overridable in unit tests for deterministic offline verification.
	bingSearchBaseURL  = "https://cn.bing.com/search"
	baikeSearchBaseURL = "https://baike.baidu.com/api/openapi/BaikeLemmaCardApi"

	htmlTagRe     = regexp.MustCompile(`(?s)<[^>]+>`)
	multiSpaceRe  = regexp.MustCompile(`\s+`)
	bingAlgoRe    = regexp.MustCompile(`(?is)<li[^>]*class="[^"]*b_algo[^"]*"[^>]*>(.*?)</li>`)
	bingTitleRe   = regexp.MustCompile(`(?is)<h2[^>]*>.*?<a[^>]*href="([^"]+)"[^>]*>(.*?)</a>`)
	bingSnippetRe = regexp.MustCompile(`(?is)<div[^>]*class="[^"]*b_caption[^"]*"[^>]*>.*?<p[^>]*>(.*?)</p>`)
	bingAltSnipRe = regexp.MustCompile(`(?is)<p[^>]*class="[^"]*b_lineclamp[^"]*"[^>]*>(.*?)</p>`)
)

// PerformWebSearch executes a fast, free, zero-API-key, China-accessible web search
// strictly bounded by an 8-second total deadline so slow networks never stall chat replies:
// 1. cn.bing.com RSS XML (fast ~4KB structured XML, ~250ms in China)
// 2. cn.bing.com HTML fallback (if RSS yields 0 items)
// 3. baike.baidu.com OpenAPI card fallback (fast ~180ms encyclopedia lookup for concept/fact queries)
func PerformWebSearch(ctx context.Context, query string, maxResults int) ([]WebSearchResult, string, error) {
	q := strings.TrimSpace(query)
	if q == "" {
		return nil, "", fmt.Errorf("搜索关键词不能为空")
	}
	if maxResults < 1 {
		maxResults = 5
	}
	if maxResults > 6 {
		maxResults = 6
	}

	searchCtx, cancel := context.WithTimeout(ctx, 8*time.Second)
	defer cancel()

	rssResults, rssErr := searchBingRSS(searchCtx, q, maxResults)
	if rssErr == nil && len(rssResults) > 0 {
		return rssResults, "bing_rss", nil
	}
	if searchCtx.Err() != nil {
		return nil, "bing_rss", fmt.Errorf("联网搜索超时（8s）")
	}

	htmlResults, htmlErr := searchBingCNHTML(searchCtx, q, maxResults)
	if htmlErr == nil && len(htmlResults) > 0 {
		return htmlResults, "bing_html", nil
	}
	if searchCtx.Err() != nil {
		return nil, "bing_html", fmt.Errorf("联网搜索超时（8s）")
	}

	baikeResults, baikeErr := searchBaiduBaike(searchCtx, q)
	if baikeErr == nil && len(baikeResults) > 0 {
		return baikeResults, "baidu_baike", nil
	}

	if rssErr != nil {
		return nil, "bing_rss", rssErr
	}
	if htmlErr != nil {
		return nil, "bing_html", htmlErr
	}
	if baikeErr != nil {
		return nil, "baidu_baike", baikeErr
	}
	return nil, "bing_rss", nil
}

func fetchSearchBody(ctx context.Context, rawURL, accept string, perAttemptTimeout time.Duration) (string, error) {
	reqCtx, cancel := context.WithTimeout(ctx, perAttemptTimeout)
	defer cancel()

	req, err := http.NewRequestWithContext(reqCtx, http.MethodGet, rawURL, nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36")
	req.Header.Set("Accept", accept)
	req.Header.Set("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8")

	resp, err := webSearchClient.Do(req)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()

	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return "", fmt.Errorf("搜索服务返回 HTTP %d", resp.StatusCode)
	}
	raw, err := io.ReadAll(io.LimitReader(resp.Body, 512<<10))
	if err != nil {
		return "", err
	}
	return string(raw), nil
}

type bingRSSFeed struct {
	Channel struct {
		Items []struct {
			Title       string `xml:"title"`
			Link        string `xml:"link"`
			Description string `xml:"description"`
		} `xml:"item"`
	} `xml:"channel"`
}

func searchBingRSS(ctx context.Context, query string, maxResults int) ([]WebSearchResult, error) {
	endpoint := fmt.Sprintf("%s?q=%s&format=rss&setlang=zh-Hans&ensearch=0", bingSearchBaseURL, url.QueryEscape(query))
	body, err := fetchSearchBody(ctx, endpoint, "application/rss+xml,application/xml,text/xml;q=0.9,*/*;q=0.8", 4*time.Second)
	if err != nil {
		return nil, err
	}
	var feed bingRSSFeed
	if err := xml.Unmarshal([]byte(body), &feed); err != nil {
		return nil, err
	}
	results := make([]WebSearchResult, 0, maxResults)
	seen := make(map[string]bool, maxResults)
	for _, it := range feed.Channel.Items {
		title := stripHTMLToText(it.Title)
		if title == "" || seen[title] {
			continue
		}
		seen[title] = true
		results = append(results, WebSearchResult{
			Title:   truncateRunes(title, 120),
			Snippet: truncateRunes(stripHTMLToText(it.Description), 300),
			URL:     strings.TrimSpace(it.Link),
		})
		if len(results) >= maxResults {
			break
		}
	}
	return results, nil
}

func searchBingCNHTML(ctx context.Context, query string, maxResults int) ([]WebSearchResult, error) {
	endpoint := fmt.Sprintf("%s?q=%s&setlang=zh-Hans&ensearch=0", bingSearchBaseURL, url.QueryEscape(query))
	page, err := fetchSearchBody(ctx, endpoint, "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8", 4*time.Second)
	if err != nil {
		return nil, err
	}

	blocks := bingAlgoRe.FindAllStringSubmatch(page, maxResults*2)
	results := make([]WebSearchResult, 0, maxResults)
	seen := make(map[string]bool, maxResults)
	for _, b := range blocks {
		if len(b) < 2 {
			continue
		}
		tm := bingTitleRe.FindStringSubmatch(b[1])
		if len(tm) < 3 {
			continue
		}
		link := strings.TrimSpace(html.UnescapeString(tm[1]))
		title := stripHTMLToText(tm[2])
		if title == "" || seen[title] {
			continue
		}

		snippet := ""
		if sm := bingSnippetRe.FindStringSubmatch(b[1]); len(sm) >= 2 {
			snippet = stripHTMLToText(sm[1])
		} else if sm := bingAltSnipRe.FindStringSubmatch(b[1]); len(sm) >= 2 {
			snippet = stripHTMLToText(sm[1])
		}

		seen[title] = true
		results = append(results, WebSearchResult{
			Title:   truncateRunes(title, 120),
			Snippet: truncateRunes(snippet, 280),
			URL:     link,
		})
		if len(results) >= maxResults {
			break
		}
	}
	return results, nil
}

type baikeCardResponse struct {
	Title    string `json:"title"`
	Desc     string `json:"desc"`
	Abstract string `json:"abstract"`
	URL      string `json:"url"`
}

func searchBaiduBaike(ctx context.Context, query string) ([]WebSearchResult, error) {
	term := strings.TrimSpace(query)
	if fields := strings.Fields(term); len(fields) > 1 {
		term = fields[0]
	}
	term = truncateRunes(term, 30)
	if term == "" {
		return nil, nil
	}

	endpoint := fmt.Sprintf("%s?scope=103&format=json&appid=379020&bk_key=%s&bk_length=600", baikeSearchBaseURL, url.QueryEscape(term))
	body, err := fetchSearchBody(ctx, endpoint, "application/json,*/*;q=0.8", 3*time.Second)
	if err != nil {
		return nil, err
	}
	var card baikeCardResponse
	if err := json.Unmarshal([]byte(body), &card); err != nil {
		return nil, err
	}
	title := strings.TrimSpace(card.Title)
	abstract := stripHTMLToText(card.Abstract)
	if title == "" || abstract == "" {
		return nil, nil
	}
	if desc := strings.TrimSpace(card.Desc); desc != "" {
		title = title + "（" + desc + "）"
	}
	return []WebSearchResult{{
		Title:   truncateRunes(title, 120),
		Snippet: truncateRunes(abstract, 320),
		URL:     strings.TrimSpace(card.URL),
	}}, nil
}

func stripHTMLToText(s string) string {
	noTags := htmlTagRe.ReplaceAllString(s, " ")
	unescaped := html.UnescapeString(noTags)
	return strings.TrimSpace(multiSpaceRe.ReplaceAllString(unescaped, " "))
}

func chineseWeekday(wd time.Weekday) string {
	switch wd {
	case time.Sunday:
		return "星期日"
	case time.Monday:
		return "星期一"
	case time.Tuesday:
		return "星期二"
	case time.Wednesday:
		return "星期三"
	case time.Thursday:
		return "星期四"
	case time.Friday:
		return "星期五"
	case time.Saturday:
		return "星期六"
	default:
		return ""
	}
}

func buildAgentOpenAITools(webSearchEnabled bool) []openAITool {
	tools := []openAITool{
		{
			Type: "function",
			Function: openAIToolFunction{
				Name:        "get_current_time",
				Description: "获取当前精准的本地日期、星期几、24小时制时间与是否工作日；可传 offset_days（如 1=明天、-1=昨天、7=下周今天）推算目标日期。",
				Parameters: map[string]any{
					"type": "object",
					"properties": map[string]any{
						"offset_days": map[string]any{
							"type":        "integer",
							"description": "可选：相对今天的天数偏移，默认 0 表示今天",
						},
					},
				},
			},
		},
	}

	if webSearchEnabled {
		tools = append(tools, openAITool{
			Type: "function",
			Function: openAIToolFunction{
				Name:        "web_search",
				Description: "免费实时联网搜索公开网页信息，用于查询实时天气、新闻热搜、最新资讯、价格汇率、行业常识、竞品参数、百科概念或任何需要上网核实的实时问题。",
				Parameters: map[string]any{
					"type": "object",
					"properties": map[string]any{
						"query": map[string]any{
							"type":        "string",
							"description": "清晰简洁的中文或英文搜索关键词（如 '北京今天天气'、'2026年黄金最新价格'）",
						},
						"limit": map[string]any{
							"type":        "integer",
							"description": "返回结果条数（默认 5，最大 6）",
						},
					},
					"required": []string{"query"},
				},
			},
		})
	}

	return tools
}

func mustJSON(v any) string {
	b, err := json.Marshal(v)
	if err != nil {
		return `{"error":"json_marshal_failed"}`
	}
	return string(b)
}

func (s *Service) executeAgentTool(ctx context.Context, name, rawArgs string, webSearchAllowed bool, webSearchCount *int) (resultJSON string, traceLabel string, usedWebSearch bool) {
	args := map[string]any{}
	if strings.TrimSpace(rawArgs) != "" {
		_ = json.Unmarshal([]byte(rawArgs), &args)
	}

	getStr := func(key string) string {
		if v, ok := args[key].(string); ok {
			return strings.TrimSpace(v)
		}
		return ""
	}
	getInt := func(key string, def int) int {
		switch v := args[key].(type) {
		case float64:
			return int(v)
		case int:
			return v
		default:
			return def
		}
	}

	switch name {
	case "get_current_time":
		offsetDays := getInt("offset_days", 0)
		if offsetDays < -365 {
			offsetDays = -365
		}
		if offsetDays > 365 {
			offsetDays = 365
		}
		now := time.Now().Local()
		target := now.AddDate(0, 0, offsetDays)
		wd := chineseWeekday(target.Weekday())
		isWeekend := target.Weekday() == time.Saturday || target.Weekday() == time.Sunday
		payload := map[string]any{
			"current_datetime": now.Format("2006-01-02 15:04:05"),
			"target_date":      target.Format("2006-01-02"),
			"target_weekday":   wd,
			"offset_days":      offsetDays,
			"is_weekend":       isWeekend,
			"is_workday":       !isWeekend,
		}
		return mustJSON(payload), fmt.Sprintf("时间查询(%s %s)", target.Format("01-02"), wd), false

	case "web_search":
		if !webSearchAllowed {
			return mustJSON(map[string]any{
				"error": "联网搜索开关已关闭",
				"hint":  "请直接结合自身知识回答。",
			}), "联网搜索(已关闭)", false
		}
		query := getStr("query")
		if query == "" {
			return mustJSON(map[string]any{"error": "请提供搜索关键词 query"}), "联网搜索(缺少关键词)", false
		}
		if *webSearchCount >= 2 {
			return mustJSON(map[string]any{
				"query": query,
				"error": "单次对话联网搜索次数已达上限（2次）",
				"hint":  "请直接结合已检索到的信息与自身知识组织最终回复，勿再调用 web_search。",
			}), fmt.Sprintf("联网搜索(%s: 达上限)", truncateRunes(query, 18)), true
		}
		*webSearchCount++

		limit := getInt("limit", 5)
		if limit < 1 {
			limit = 5
		}
		if limit > 6 {
			limit = 6
		}

		results, source, err := PerformWebSearch(ctx, query, limit)
		if err != nil {
			s.store.AddEvent("WARN", "AGENT_WEB", "", fmt.Sprintf("Agent 联网搜索失败：%s", query), err.Error())
			return mustJSON(map[string]any{
				"query":   query,
				"source":  source,
				"error":   "联网搜索暂时不可用：" + err.Error(),
				"hint":    "请勿继续重复调用 web_search，直接结合自身知识与上下文如实作答。",
				"results": []WebSearchResult{},
			}), fmt.Sprintf("联网搜索:%s(失败)", truncateRunes(query, 18)), true
		}

		if len(results) == 0 {
			return mustJSON(map[string]any{
				"query":   query,
				"source":  source,
				"count":   0,
				"hint":    "未命中有效网页结果，请勿反复重试搜索，直接基于已有知识与上下文如实作答。",
				"results": []WebSearchResult{},
			}), fmt.Sprintf("联网搜索:%s(0条)", truncateRunes(query, 18)), true
		}

		s.store.AddEvent("OK", "AGENT_WEB", "", fmt.Sprintf("Agent 联网搜索「%s」命中 %d 条（%s）", truncateRunes(query, 28), len(results), source), results[0].Title)
		return mustJSON(map[string]any{
			"query":   query,
			"source":  source,
			"count":   len(results),
			"results": results,
		}), fmt.Sprintf("联网搜索:%s(%s,%d条)", truncateRunes(query, 18), source, len(results)), true

	default:
		return mustJSON(map[string]any{"error": "未知工具：" + name}), name + "(未知)", false
	}
}
