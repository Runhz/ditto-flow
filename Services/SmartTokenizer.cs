using System.Text;
using System.Text.RegularExpressions;

namespace DittoFlow.Services;

/// <summary>
/// 高性能离线中英文智能分词引擎（大爆炸分词），支持实体抽取与中文最大正向切词。
/// </summary>
public static partial class SmartTokenizer
{
    // 实体匹配模式：URL、邮箱、手机号/固话、IPv4、十六进制颜色、数字代码/单号、英文标识符
    private static readonly Regex EntityRegex = new(
        @"(https?://[^\s，。；！？]+)" +
        @"|([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})" +
        @"|(\+?[0-9]{1,4}[-.\s]?[0-9]{3,4}[-.\s]?[0-9]{4})" +
        @"|(1[3-9]\d{9})" +
        @"|(\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b)" +
        @"|(#[0-9a-fA-F]{3,8}\b)" +
        @"|(\b[A-Za-z0-9_-]{4,}\b)" +
        @"|([a-zA-Z]+(?:'[a-zA-Z]+)?)" +
        @"|(\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 标点与分隔符
    private static readonly char[] Punctuations =
    [
        ' ', '\t', '\r', '\n', ',', '.', ';', ':', '!', '?', '(', ')', '[', ']', '{', '}',
        '<', '>', '\"', '\'', '`', '~', '@', '#', '$', '%', '^', '&', '*', '_', '+', '=',
        '|', '\\', '/', '，', '。', '；', '：', '！', '？', '（', '）', '【', '】', '《', '》',
        '“', '”', '‘', '’', '、', '—', '…', '·', '￥'
    ];

    // 高频常用词汇词表（用于提升切词质量，涵盖地名、组织、业务、技术、常见词汇）
    private static readonly HashSet<string> CommonDictionary = new(StringComparer.Ordinal)
    {
        // 常见技术与办公词汇
        "剪贴板", "历史记录", "快捷键", "复制", "粘贴", "设置", "选项", "保存", "取消", "确定",
        "搜索", "筛选", "收藏", "删除", "清空", "刷新", "关于", "版本", "离线", "在线",
        "数据库", "文件", "文件夹", "图像", "图片", "截图", "文本", "代码", "链接", "颜色",
        "用户名", "密码", "邮箱", "手机号", "验证码", "订单号", "单号", "快递", "物流", "收件人",
        "发件人", "地址", "电话", "公司", "项目", "模块", "接口", "方法", "函数", "变量",
        "客户端", "服务端", "前端", "后端", "全栈", "设计", "架构", "重构", "优化", "测试",
        "微信", "企微", "钉钉", "飞书", "浏览器", "网页", "文档", "表格", "幻灯片", "邮件",
        
        // 常见行政与地址词汇
        "中国", "北京", "上海", "广州", "深圳", "杭州", "南京", "成都", "武汉", "西安",
        "重庆", "天津", "苏州", "长沙", "郑州", "东莞", "青岛", "合肥", "佛山", "宁波",
        "省", "市", "区", "县", "镇", "乡", "街道", "路", "街", "道", "巷", "弄",
        "号", "弄", "栋", "幢", "单元", "室", "房", "层", "大厦", "广场", "园区", "大楼",

        // 常用语、代词与连接词
        "什么", "怎么", "如何", "为什么", "可以", "能够", "需要", "应该", "必须",
        "现在", "今天", "明天", "昨天", "上午", "下午", "晚上", "时间", "日期",
        "第一", "第二", "最后", "全部", "所有", "部分", "很多", "一些", "非常"
    };

    /// <summary>
    /// 对输入文本进行智能分词，返回有序且过滤掉空白和纯符号的词条列表。
    /// </summary>
    /// <param name="text">输入文本</param>
    /// <param name="distinct">是否去重（默认 true，保持界面清爽）</param>
    /// <param name="maxTokens">最多返回的词汇数量（默认 60 个）</param>
    /// <returns>分词结果列表</returns>
    public static List<string> Tokenize(string? text, bool distinct = true, int maxTokens = 60)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        var results = new List<string>();
        var seen = distinct ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

        void AddToken(string token)
        {
            var trimmed = token.Trim(Punctuations);
            if (string.IsNullOrWhiteSpace(trimmed)) return;
            if (trimmed.Length == 1 && char.IsPunctuation(trimmed[0])) return;
            if (seen is not null && !seen.Add(trimmed)) return;
            if (results.Count < maxTokens)
            {
                results.Add(trimmed);
            }
        }

        // 1. 扫描与提取实体（URL、Email、手机号、英文标识符、纯数字）
        var matches = EntityRegex.Matches(text);
        var lastIndex = 0;

        foreach (Match match in matches)
        {
            if (results.Count >= maxTokens) break;

            // 实体之前的非英文区间（通常包含中文或混排文本）
            if (match.Index > lastIndex)
            {
                var span = text.Substring(lastIndex, match.Index - lastIndex);
                SegmentChineseAndText(span, AddToken);
            }

            // 添加当前实体
            AddToken(match.Value);
            lastIndex = match.Index + match.Length;
        }

        // 尾部剩余文本
        if (lastIndex < text.Length && results.Count < maxTokens)
        {
            var remaining = text[lastIndex..];
            SegmentChineseAndText(remaining, AddToken);
        }

        return results;
    }

    /// <summary>
    /// 中文与混排文本的正向最大匹配切词（Forward Maximum Matching）
    /// </summary>
    private static void SegmentChineseAndText(string text, Action<string> emit)
    {
        var buffer = new StringBuilder();

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch) || Array.IndexOf(Punctuations, ch) >= 0)
            {
                if (buffer.Length > 0)
                {
                    SegmentBuffer(buffer.ToString(), emit);
                    buffer.Clear();
                }
                continue;
            }

            buffer.Append(ch);
        }

        if (buffer.Length > 0)
        {
            SegmentBuffer(buffer.ToString(), emit);
        }
    }

    private static void SegmentBuffer(string segment, Action<string> emit)
    {
        var cursor = 0;
        const int maxWordLength = 5;

        while (cursor < segment.Length)
        {
            var matched = false;
            var currentLength = Math.Min(maxWordLength, segment.Length - cursor);

            // 从最长词尝试匹配到 2 字词
            for (var len = currentLength; len >= 2; len--)
            {
                var candidate = segment.Substring(cursor, len);
                if (CommonDictionary.Contains(candidate))
                {
                    emit(candidate);
                    cursor += len;
                    matched = true;
                    break;
                }
            }

            if (matched) continue;

            // 如果没在词典中命中，若是连续 2~4 个汉字，并且没有特殊标点，按 2~3 字切分或单字输出
            if (cursor + 2 <= segment.Length && IsAllChinese(segment.Substring(cursor, 2)))
            {
                // 探测 3 字符块（如 "海淀区"）
                if (cursor + 3 <= segment.Length && IsAddressOrSuffix(segment[cursor + 2]))
                {
                    emit(segment.Substring(cursor, 3));
                    cursor += 3;
                    continue;
                }

                emit(segment.Substring(cursor, 2));
                cursor += 2;
                continue;
            }

            // 单字回退
            emit(segment.Substring(cursor, 1));
            cursor++;
        }
    }

    private static bool IsAllChinese(string s) =>
        s.All(c => c >= 0x4e00 && c <= 0x9fa5);

    private static bool IsAddressOrSuffix(char c) =>
        c is '省' or '市' or '区' or '县' or '镇' or '路' or '街' or '号' or '楼' or '室' or '部' or '厅' or '院';
}
