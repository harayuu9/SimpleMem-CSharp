using SimpleMem.Configuration;
using SimpleMem.Models;
using SimpleMem.Tests.E2E.Fixtures;
using SimpleMem.Tests.E2E.Helpers;
using Xunit;

namespace SimpleMem.Tests.E2E;

[Collection("E2E")]
public sealed class LifecycleTests
{
    [Fact]
    public async Task FullLifecycle_CreateAddFinalizeAskClearDispose_Succeeds()
    {
        if (!TestConfig.HasApiKey) return;

        var dbPath = Path.Combine(Path.GetTempPath(), $"simplemem_lifecycle_{Guid.NewGuid():N}.db");

        try
        {
            var options = new SimpleMemOptions
            {
                ApiKey = TestConfig.ApiKey!,
                LlmModel = "gpt-4.1-mini",
                EmbeddingModel = "text-embedding-3-small",
                EmbeddingDimension = 1536,
                DatabasePath = dbPath,
                TableName = "test_lifecycle",
                EnableReflection = false,
                EnableParallelProcessing = false,
                EnableParallelRetrieval = false,
            };

            await using var system = await SimpleMemSystem.CreateAsync(options, clearDb: true);

            // 対話追加
            await system.AddDialogueAsync("Eve",
                "The project deadline is March 15, 2026.",
                "2026-02-01T09:00:00");
            await system.AddDialogueAsync("Frank",
                "We need to submit the final report to Acme Corp by then.",
                "2026-02-01T09:01:00");

            await system.FinalizeAsync();

            // メモリ生成確認
            var memories = await system.GetAllMemoriesAsync();
            Assert.NotEmpty(memories);

            // 質問して回答検証
            var answer = await system.AskAsync("When is the project deadline?");
            AssertionHelpers.AssertValidAnswer(answer);
            AssertionHelpers.AssertContainsAnyKeyword(answer, "march", "15", "2026");

            // クリア後は空
            await system.ClearAsync();
            var afterClear = await system.GetAllMemoriesAsync();
            Assert.Empty(afterClear);
        }
        finally
        {
            CleanupDatabase(dbPath);
        }
    }

    [Fact]
    public async Task AddDialoguesAsync_BatchAdd_Works()
    {
        if (!TestConfig.HasApiKey) return;

        var dbPath = Path.Combine(Path.GetTempPath(), $"simplemem_batch_{Guid.NewGuid():N}.db");

        try
        {
            var options = new SimpleMemOptions
            {
                ApiKey = TestConfig.ApiKey!,
                LlmModel = "gpt-4.1-mini",
                EmbeddingModel = "text-embedding-3-small",
                EmbeddingDimension = 1536,
                DatabasePath = dbPath,
                TableName = "test_batch",
                EnableReflection = false,
                EnableParallelProcessing = false,
                EnableParallelRetrieval = false,
            };

            await using var system = await SimpleMemSystem.CreateAsync(options, clearDb: true);

            var dialogues = new List<Dialogue>
            {
                new(1, "Grace", "The new office is located at 123 Main Street, Seattle.", "2026-01-10T10:00:00"),
                new(2, "Henry", "We should order furniture from IKEA for the new office.", "2026-01-10T10:01:00"),
                new(3, "Grace", "The landlord is Mr. Johnson, contact him at 555-0123.", "2026-01-10T10:02:00"),
            };

            await system.AddDialoguesAsync(dialogues);
            await system.FinalizeAsync();

            var memories = await system.GetAllMemoriesAsync();
            Assert.NotEmpty(memories);

            var answer = await system.AskAsync("Where is the new office?");
            AssertionHelpers.AssertValidAnswer(answer);
            AssertionHelpers.AssertContainsAnyKeyword(answer, "123 main", "seattle");
        }
        finally
        {
            CleanupDatabase(dbPath);
        }
    }

    private static void CleanupDatabase(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath)!;
        var name = Path.GetFileName(dbPath);
        foreach (var file in Directory.GetFiles(dir, name + "*"))
        {
            try { File.Delete(file); }
            catch { /* best effort */ }
        }
    }
}
