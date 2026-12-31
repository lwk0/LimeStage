using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LimeStage.Services;

/// <summary>一次在线查词的结果：主词条（音标 + 多行释义），或查不到时的候选词条列表。</summary>
public sealed class DictLookupResult
{
    /// <summary>命中主词条时的词头（如 hello / 苹果）；未命中时保留输入。</summary>
    public string Word { get; set; } = "";

    /// <summary>音标（仅英汉词条可能有），已带斜杠。</summary>
    public string Phonetic { get; set; } = "";

    /// <summary>释义/翻译行（英汉为中文释义，汉英为英文翻译）。</summary>
    public List<string> Meanings { get; } = new();

    /// <summary>未命中主词条时，词典给出的候选词条（entry + 中文说明）。</summary>
    public List<(string Entry, string Explain)> Suggestions { get; } = new();

    /// <summary>美音音频地址（必应词典的 mp3，可为空 → 回退有道发音）。</summary>
    public string UsAudioUrl { get; set; } = "";

    /// <summary>英音音频地址。</summary>
    public string UkAudioUrl { get; set; } = "";

    /// <summary>单一发音地址（百度翻译只有一种朗读音，非空时显示单个“发音”按钮）。</summary>
    public string SpeakAudioUrl { get; set; } = "";
}

/// <summary>
/// 在线词典查询（英汉 + 汉英）。使用有道词典公开接口：
/// 1) jsonapi 取详细词条（ec = 英汉，ce = 汉英）；
/// 2) 详细词条为空时用 suggest 接口返回候选词条（拼写纠错 / 相关词组）。
/// 纯 HTTP + System.Text.Json，不引入第三方库。
/// </summary>
public static class DictionaryService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) LimeStage/1.0");
        return client;
    }

    public static async Task<DictLookupResult> QueryAsync(string query, CancellationToken ct = default)
    {
        var q = (query ?? "").Trim();
        var result = new DictLookupResult { Word = q };
        if (q.Length == 0) return result;

        Exception? lastError = null;

        // 1) 详细词条：英汉 ec / 汉英 ce
        try
        {
            var url = "https://dict.youdao.com/jsonapi?q=" + Uri.EscapeDataString(q);
            var json = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            ParseDetail(doc.RootElement, result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { lastError = ex; }

        if (result.Meanings.Count > 0) return result;

        // 2) 详细词条为空：用 suggest 给出候选词条
        try
        {
            var url = "https://dict.youdao.com/suggest?num=8&ver=3.0&doctype=json&cache=false&le=en&q="
                      + Uri.EscapeDataString(q);
            var json = await Http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            ParseSuggest(doc.RootElement, result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { lastError = ex; }

        if (result.Meanings.Count == 0 && result.Suggestions.Count == 0 && lastError is not null)
            throw lastError;

        return result;
    }

    // ---------- 发音 & 其他数据来源 ----------

    /// <summary>有道发音地址：type=2 美音，type=1 英音；中英文都可用。</summary>
    public static string VoiceUrl(string word, bool us)
        => $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(word)}&type={(us ? 2 : 1)}";

    /// <summary>
    /// 用和查词相同的 HttpClient（带浏览器 UA）下载发音音频。
    /// 不直接把 URL 交给 MediaPlayer：个别发音源对 MediaPlayer 的 UA 不友好（中文词尤其容易没声音）。
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType)> DownloadAudioAsync(string url, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (!mediaType.StartsWith("audio", StringComparison.OrdinalIgnoreCase)
            && !mediaType.Contains("mpeg", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("发音地址没有返回音频数据");
        }
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 200) throw new InvalidOperationException("发音音频为空");
        return (bytes, mediaType.StartsWith("audio", StringComparison.OrdinalIgnoreCase) ? mediaType : "audio/mpeg");
    }

    /// <summary>必应词典：抓取 cn.bing.com/dict 词典页（qdef 正文区），取词头、美/英音标与发音 mp3、简明释义。</summary>
    public static async Task<DictLookupResult> QueryBingDictAsync(string query, CancellationToken ct = default)
    {
        var q = (query ?? "").Trim();
        var result = new DictLookupResult { Word = q };
        if (q.Length == 0) return result;

        var url = "https://cn.bing.com/dict/search?q=" + Uri.EscapeDataString(q) + "&FORM=HDRSC6";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync(ct);

        // 只解析词典正文区（class="qdef" 到第一个 </ul>），避免被样式/脚本里的同名类干扰
        var start = html.IndexOf("class=\"qdef\"", StringComparison.Ordinal);
        if (start < 0) return result;
        var end = html.IndexOf("</ul>", start, StringComparison.Ordinal);
        if (end < 0) end = Math.Min(html.Length, start + 20000);
        var region = html.Substring(start, end - start);

        var hw = Regex.Match(region, "<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline);
        if (hw.Success)
        {
            var w = CleanHtml(hw.Groups[1].Value);
            if (w.Length > 0) result.Word = w;
        }

        var usText = CleanHtml(Regex.Match(region, "class=\"hd_prUS[^\"]*\">(.*?)</div>", RegexOptions.Singleline).Groups[1].Value);
        var ukText = CleanHtml(Regex.Match(region, "class=\"hd_pr b_primtxt[^\"]*\">(.*?)</div>", RegexOptions.Singleline).Groups[1].Value);
        var pinyinText = CleanHtml(Regex.Match(region, "class=\"hd_p1_1[^\"]*\"[^>]*>(.*?)</div>", RegexOptions.Singleline).Groups[1].Value);

        var usPh = PickPhonetic(usText);
        var ukPh = PickPhonetic(ukText);
        if (usPh.Length > 0 && ukPh.Length > 0) result.Phonetic = $"美 {usPh}   英 {ukPh}";
        else if (usPh.Length == 0 && ukPh.Length == 0) result.Phonetic = PickPhonetic(pinyinText);
        else result.Phonetic = usPh.Length > 0 ? usPh : ukPh;

        // 发音 mp3（页面里是相对地址，补全域名）
        var usLink = Regex.Match(region, "id=\"bigaud_us\"[^>]*data-mp3link=\"([^\"]+)\"");
        if (usLink.Success) result.UsAudioUrl = AbsBingUrl(usLink.Groups[1].Value);
        var ukLink = Regex.Match(region, "id=\"bigaud_uk\"[^>]*data-mp3link=\"([^\"]+)\"");
        if (ukLink.Success) result.UkAudioUrl = AbsBingUrl(ukLink.Groups[1].Value);

        // 简明释义：<li><span class="pos">n.</span><span class="def ...">尝试；试图…</span></li>
        foreach (Match li in Regex.Matches(region,
                     "<li>\\s*<span class=\"pos[^\"]*\">(.*?)</span>\\s*<span class=\"def[^\"]*\">(.*?)</li>",
                     RegexOptions.Singleline))
        {
            var pos = CleanHtml(li.Groups[1].Value);
            var def = CleanHtml(li.Groups[2].Value);
            if (def.Length == 0) continue;
            result.Meanings.Add(pos.Length > 0 ? $"{pos} {def}" : def);
        }
        return result;
    }

    private static string PickPhonetic(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var m = Regex.Match(s, "\\[[^\\]]*\\]");
        if (m.Success) return m.Value;
        // 没有方括号时去掉开头的“美/英国”
        return Regex.Replace(s, "^(英国|美)", "").Trim();
    }

    private static string AbsBingUrl(string link)
    {
        link = System.Net.WebUtility.HtmlDecode(link).Trim();
        if (link.StartsWith("//", StringComparison.Ordinal)) return "https:" + link;
        if (link.StartsWith("/", StringComparison.Ordinal)) return "https://cn.bing.com" + link;
        return link;
    }

    /// <summary>
    /// 百度翻译/词典（fanyi.baidu.com/sug）：返回 k 词条 + v 释义，英汉、汉英都支持；
    /// 第一条是主词条，其余作为相关词条。
    /// </summary>
    public static async Task<DictLookupResult> QueryBaiduAsync(string query, CancellationToken ct = default)
    {
        var q = (query ?? "").Trim();
        var result = new DictLookupResult { Word = q };
        if (q.Length == 0) return result;

        using var body = new FormUrlEncodedContent(new Dictionary<string, string> { ["kw"] = q });
        using var resp = await Http.PostAsync("https://fanyi.baidu.com/sug", body, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || TryGet(root, "data") is not JsonElement data
            || data.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        var first = true;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var k = GetString(item, "k").Trim();
            var v = GetString(item, "v").Trim();
            if (k.Length == 0) continue;

            if (first)
            {
                first = false;
                result.Word = k;
                // "vt. 尝试; 试图 n. 进攻; 尝试，冲击" → 按词性拆成多行
                foreach (var part in Regex.Split(v,
                             "(?<=\\S)\\s+(?=(?:n|v|vt|vi|adj|adv|prep|pron|conj|num|art|int|aux|abbr)\\.\\s)"))
                {
                    var line = part.Trim();
                    if (line.Length > 0) result.Meanings.Add(line);
                }
            }
            else
            {
                result.Suggestions.Add((k, v));
            }
            if (result.Suggestions.Count >= 10) break;
        }

        var speakWord = result.Word.Length > 0 ? result.Word : q;
        result.SpeakAudioUrl = BaiduVoiceUrl(speakWord);
        return result;
    }

    /// <summary>百度朗读地址：中文词用 zh、英文词用 en（只有一种音，不分美/英）。</summary>
    public static string BaiduVoiceUrl(string word)
    {
        var hasCjk = word.Any(c => c >= 0x4E00 && c <= 0x9FFF);
        var lan = hasCjk ? "zh" : "en";
        return $"https://fanyi.baidu.com/gettts?lan={lan}&text={Uri.EscapeDataString(word)}&spd=3&source=web";
    }

    private static string CleanHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var noTags = Regex.Replace(html, "<[^>]+>", "");
        return Regex.Replace(System.Net.WebUtility.HtmlDecode(noTags), "\\s+", " ").Trim();
    }

    // ---------- 解析 ----------

    private static void ParseDetail(JsonElement root, DictLookupResult result)
    {
        // 英汉：ec.word[0] = { ukphone, usphone, return-phrase, trs[].tr[].l.i[] }
        if (TryGet(root, "ec") is JsonElement ec
            && TryGet(ec, "word") is JsonElement ecWords
            && ecWords.ValueKind == JsonValueKind.Array)
        {
            foreach (var word in ecWords.EnumerateArray())
            {
                if (word.ValueKind != JsonValueKind.Object) continue;
                var phrase = GetString(word, "return-phrase");
                if (!string.IsNullOrWhiteSpace(phrase)) result.Word = phrase;

                var phone = GetString(word, "usphone");
                if (string.IsNullOrWhiteSpace(phone)) phone = GetString(word, "ukphone");
                if (!string.IsNullOrWhiteSpace(phone)) result.Phonetic = "/" + phone.Trim().Trim('/') + "/";

                CollectTrs(word, result.Meanings, splitSemicolon: false);
                if (result.Meanings.Count > 0) return;
            }
        }

        // 汉英：ce.word[0] = { return-phrase, trs[].tr[].l = { "#tran": "苹果；苹果树；…" } }
        if (TryGet(root, "ce") is JsonElement ce
            && TryGet(ce, "word") is JsonElement ceWords
            && ceWords.ValueKind == JsonValueKind.Array)
        {
            foreach (var word in ceWords.EnumerateArray())
            {
                if (word.ValueKind != JsonValueKind.Object) continue;
                if (TryGet(word, "return-phrase") is JsonElement rp)
                {
                    var s = ExtractText(rp);
                    if (!string.IsNullOrWhiteSpace(s)) result.Word = s.Trim();
                }
                CollectTrs(word, result.Meanings, splitSemicolon: true);
                if (result.Meanings.Count > 0) return;
            }
        }
    }

    private static void CollectTrs(JsonElement word, List<string> meanings, bool splitSemicolon)
    {
        if (TryGet(word, "trs") is not JsonElement trs || trs.ValueKind != JsonValueKind.Array) return;

        var raw = new List<string>();
        foreach (var trsItem in trs.EnumerateArray())
        {
            if (TryGet(trsItem, "tr") is not JsonElement trArr || trArr.ValueKind != JsonValueKind.Array) continue;
            foreach (var tr in trArr.EnumerateArray())
                CollectLines(TryGet(tr, "l"), raw);
        }

        foreach (var line in raw)
        {
            if (!splitSemicolon)
            {
                AddLine(meanings, line);
                continue;
            }
            var parts = line.Split(new[] { '；', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) AddLine(meanings, line);
            foreach (var p in parts) AddLine(meanings, p);
        }
    }

    private static void CollectLines(JsonElement? nodeOpt, List<string> lines)
    {
        if (nodeOpt is not JsonElement node) return;
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                AddLine(lines, node.GetString());
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray()) CollectLines(item, lines);
                break;
            case JsonValueKind.Object:
                if (TryGet(node, "i") is JsonElement i) CollectLines(i, lines);
                if (TryGet(node, "#tran") is JsonElement t) CollectLines(t, lines);
                break;
        }
    }

    private static string ExtractText(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                return node.GetString() ?? "";
            case JsonValueKind.Object:
                if (TryGet(node, "i") is JsonElement i)
                {
                    if (i.ValueKind == JsonValueKind.String) return i.GetString() ?? "";
                    if (i.ValueKind == JsonValueKind.Array)
                        return string.Join("", i.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()));
                }
                return "";
            default:
                return "";
        }
    }

    private static void ParseSuggest(JsonElement root, DictLookupResult result)
    {
        if (TryGet(root, "data") is not JsonElement data) return;
        if (TryGet(data, "entries") is not JsonElement entries || entries.ValueKind != JsonValueKind.Array) return;

        foreach (var item in entries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var entry = GetString(item, "entry");
            var explain = GetString(item, "explain");
            if (string.IsNullOrWhiteSpace(entry)) continue;
            result.Suggestions.Add((entry, explain ?? ""));
        }
    }

    private static void AddLine(List<string> lines, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var t = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (t.Length > 0) lines.Add(t);
    }

    private static JsonElement? TryGet(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? v : null;

    private static string GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Array => string.Join(" ", v.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
            _ => "",
        };
    }
}
