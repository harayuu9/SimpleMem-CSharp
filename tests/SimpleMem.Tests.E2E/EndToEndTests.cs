using SimpleMem.Tests.E2E.Fixtures;
using SimpleMem.Tests.E2E.Helpers;
using Xunit;

namespace SimpleMem.Tests.E2E;

[Collection("E2E")]
public sealed class EndToEndTests : IClassFixture<SimpleMemFixture>
{
    private readonly SimpleMemFixture _fixture;

    public EndToEndTests(SimpleMemFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Ask_WhenAndWhereAliceAndBobMeet_ReturnsStarbucksAndTime()
    {
        if (!TestConfig.HasApiKey) return;

        var answer = await _fixture.System.AskAsync("When and where will Alice and Bob meet?");

        AssertionHelpers.AssertValidAnswer(answer);
        AssertionHelpers.AssertContainsAnyKeyword(answer, "starbucks");
        AssertionHelpers.AssertContainsAnyKeyword(answer, "16", "2pm", "2:00", "14:00", "tomorrow");
    }

    [Fact]
    public async Task Ask_AboutSarahsJob_ReturnsDeltaCorpAndTokyo()
    {
        if (!TestConfig.HasApiKey) return;

        var answer = await _fixture.System.AskAsync("What job opportunity does Sarah have?");

        AssertionHelpers.AssertValidAnswer(answer);
        AssertionHelpers.AssertContainsAnyKeyword(answer, "delta", "tokyo");
    }

    [Fact]
    public async Task Ask_AboutRevenue_ReturnsCorrectFigures()
    {
        if (!TestConfig.HasApiKey) return;

        var answer = await _fixture.System.AskAsync("What does the quarterly report show about revenue?");

        AssertionHelpers.AssertValidAnswer(answer);
        AssertionHelpers.AssertContainsAnyKeyword(answer, "15%", "2.3", "million", "increase");
    }

    [Fact]
    public async Task Ask_AboutBudgetMeeting_ReturnsCharlieAndFriday()
    {
        if (!TestConfig.HasApiKey) return;

        var answer = await _fixture.System.AskAsync("When is the budget meeting and who is it with?");

        AssertionHelpers.AssertValidAnswer(answer);
        AssertionHelpers.AssertContainsAnyKeyword(answer, "charlie");
        AssertionHelpers.AssertContainsAnyKeyword(answer, "friday", "10");
    }

    [Fact]
    public async Task GetAllMemories_AfterFinalize_ReturnsNonEmptyList()
    {
        if (!TestConfig.HasApiKey) return;

        var memories = await _fixture.System.GetAllMemoriesAsync();

        Assert.NotEmpty(memories);
        Assert.True(memories.Count >= 3,
            $"Expected at least 3 memory entries but got {memories.Count}");
    }

    [Fact]
    public async Task GetAllMemories_EntriesHaveRequiredFields()
    {
        if (!TestConfig.HasApiKey) return;

        var memories = await _fixture.System.GetAllMemoriesAsync();

        foreach (var memory in memories)
        {
            Assert.False(string.IsNullOrWhiteSpace(memory.EntryId),
                "EntryId should not be empty");
            Assert.False(string.IsNullOrWhiteSpace(memory.LosslessRestatement),
                "LosslessRestatement should not be empty");
            Assert.NotNull(memory.Keywords);
            Assert.True(memory.Keywords.Count > 0,
                $"Memory '{memory.LosslessRestatement[..Math.Min(50, memory.LosslessRestatement.Length)]}...' should have keywords");
        }
    }

    [Fact]
    public async Task GetAllMemories_PersonsExtractedCorrectly()
    {
        if (!TestConfig.HasApiKey) return;

        var memories = await _fixture.System.GetAllMemoriesAsync();
        var allPersons = memories
            .SelectMany(m => m.Persons)
            .Select(p => p.ToLowerInvariant())
            .Distinct()
            .ToList();

        Assert.Contains(allPersons, p => p.Contains("alice") || p.Contains("bob"));
    }
}
