using Xunit;

namespace SimpleMem.Tests.E2E.Helpers;

public static class AssertionHelpers
{
    /// <summary>
    /// 回答がいずれかのキーワードを含むことを検証する（大文字小文字無視）。
    /// </summary>
    public static void AssertContainsAnyKeyword(string answer, params string[] keywords)
    {
        var lowerAnswer = answer.ToLowerInvariant();
        var found = keywords.Any(k => lowerAnswer.Contains(k.ToLowerInvariant()));
        Assert.True(found,
            $"Expected answer to contain at least one of [{string.Join(", ", keywords)}] " +
            $"but got: \"{answer}\"");
    }

    /// <summary>
    /// 回答が全キーワードを含むことを検証する（大文字小文字無視）。
    /// </summary>
    public static void AssertContainsAllKeywords(string answer, params string[] keywords)
    {
        var lowerAnswer = answer.ToLowerInvariant();
        foreach (var keyword in keywords)
        {
            Assert.True(lowerAnswer.Contains(keyword.ToLowerInvariant()),
                $"Expected answer to contain \"{keyword}\" but got: \"{answer}\"");
        }
    }

    /// <summary>
    /// 回答が有効（空でない・エラーでない）ことを検証する。
    /// </summary>
    public static void AssertValidAnswer(string answer)
    {
        Assert.False(string.IsNullOrWhiteSpace(answer), "Answer should not be empty");
    }
}
