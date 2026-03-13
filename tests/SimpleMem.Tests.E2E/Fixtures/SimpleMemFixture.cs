using Microsoft.Extensions.Logging;
using SimpleMem.Configuration;
using SimpleMem.Models;
using Xunit;

namespace SimpleMem.Tests.E2E.Fixtures;

public static class TestConfig
{
    public static string? ApiKey => Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    public static bool HasApiKey => !string.IsNullOrEmpty(ApiKey);
}

/// <summary>
/// 共有フィクスチャ: テスト対話を事前にロード・Finalizeしておくことで、
/// 各テストメソッドでAddDialogue+Finalizeの高コストな処理を繰り返さない。
/// </summary>
public sealed class SimpleMemFixture : IAsyncLifetime
{
    public SimpleMemSystem System { get; private set; } = null!;
    public string DatabasePath { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (!TestConfig.HasApiKey)
            return;

        DatabasePath = Path.Combine(Path.GetTempPath(), $"simplemem_e2e_{Guid.NewGuid():N}.db");

        var options = new SimpleMemOptions
        {
            ApiKey = TestConfig.ApiKey!,
            LlmModel = "gpt-4.1-mini",
            EmbeddingModel = "text-embedding-3-small",
            EmbeddingDimension = 1536,
            DatabasePath = DatabasePath,
            TableName = "test_memory",
            WindowSize = 40,
            OverlapSize = 2,
            EnablePlanning = true,
            EnableReflection = false,
            MaxReflectionRounds = 0,
            UseStreaming = true,
            EnableParallelProcessing = false,
            EnableParallelRetrieval = false,
        };

        using var loggerFactory = LoggerFactory.Create(b =>
        {
            b.AddConsole();
            b.SetMinimumLevel(LogLevel.Information);
        });

        System = await SimpleMemSystem.CreateAsync(options, clearDb: true, loggerFactory);

        // 多角的な事実を含むテスト対話データ
        await System.AddDialogueAsync("Alice",
            "Bob, let's meet at Starbucks tomorrow at 2pm to discuss the new product.",
            "2025-11-15T14:30:00");
        await System.AddDialogueAsync("Bob",
            "Okay, I'll prepare the market research materials.",
            "2025-11-15T14:31:00");
        await System.AddDialogueAsync("Alice",
            "Also, remember the budget meeting with Charlie on Friday at 10am in Conference Room B.",
            "2025-11-15T14:32:00");
        await System.AddDialogueAsync("Bob",
            "Got it. By the way, I heard that Delta Corp offered Sarah a job in Tokyo starting January 2026.",
            "2025-11-15T14:33:00");
        await System.AddDialogueAsync("Alice",
            "Really? That's exciting for her. She's been wanting to work abroad since graduating from MIT.",
            "2025-11-15T14:34:00");
        await System.AddDialogueAsync("Bob",
            "Yes. Also, the quarterly report shows revenue increased 15% to $2.3 million this quarter.",
            "2025-11-15T14:35:00");
        await System.AddDialogueAsync("Alice",
            "Great news. Let's present that at the board meeting next Wednesday at 3pm.",
            "2025-11-15T14:36:00");

        await System.FinalizeAsync();
    }

    public async Task DisposeAsync()
    {
        if (System is not null)
            await System.DisposeAsync();

        if (DatabasePath is not null)
        {
            var dir = Path.GetDirectoryName(DatabasePath)!;
            var name = Path.GetFileName(DatabasePath);
            foreach (var file in Directory.GetFiles(dir, name + "*"))
            {
                try { File.Delete(file); }
                catch { /* best effort */ }
            }
        }
    }
}
