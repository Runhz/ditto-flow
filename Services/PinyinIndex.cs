using System.Text;
using ToolGood.Words.Pinyin;

namespace DittoFlow.Services;

/// <summary>
/// 生成拼音检索串："微信 App" → "weixinapp wxapp"（全拼 + 首字母，英文数字原样保留）。
/// 只对含中文的文本计算，且只取前 500 字，存进 clips.pinyin 供 FTS / LIKE 检索，所以 "wx" "weixin" 都能搜到微信。
/// </summary>
public static class PinyinIndex
{
    private const int MaxSourceLength = 500;

    public static string Build(string? text)
    {
        if (string.IsNullOrEmpty(text) || !ContainsCjk(text)) return string.Empty;
        var source = text.Length > MaxSourceLength ? text[..MaxSourceLength] : text;
        string[] syllables;
        try
        {
            // 按词组取读音（银行 → yin hang），比逐字取更少出错；返回数组与源字符一一对应
            syllables = WordsHelper.GetPinyinList(source, false);
        }
        catch
        {
            return string.Empty;
        }
        if (syllables.Length != source.Length) return string.Empty;

        var full = new StringBuilder(source.Length * 3);
        var initials = new StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            if (IsCjk(ch))
            {
                var syllable = syllables[i].ToLowerInvariant();
                if (syllable.Length == 0 || !char.IsAsciiLetter(syllable[0])) continue;
                full.Append(syllable);
                initials.Append(syllable[0]);
            }
            else if (char.IsAsciiLetterOrDigit(ch))
            {
                var lower = char.ToLowerInvariant(ch);
                full.Append(lower);
                initials.Append(lower);
            }
            // 标点和空白直接丢弃：用户输入 "weixin" 时不会带上原文里的分隔符
        }
        return full.Length == 0 ? string.Empty : full + " " + initials;
    }

    public static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (IsCjk(ch)) return true;
        }
        return false;
    }

    private static bool IsCjk(char ch) => ch is >= '一' and <= '鿿' or >= '㐀' and <= '䶿';
}
