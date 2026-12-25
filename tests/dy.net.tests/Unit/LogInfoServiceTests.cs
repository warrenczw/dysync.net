using dy.net.Controllers;
using dy.net.model.dto;
using dy.net.service;
using Microsoft.AspNetCore.Mvc;
using System.Text;
using Xunit;

namespace dy.net.tests.Unit;

public class LogInfoServiceTests : IDisposable
{
    private readonly string _logDir;
    private readonly LogInfoService _service = new();

    public LogInfoServiceTests()
    {
        _logDir = Path.Combine(Path.GetTempPath(), "dysync-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_logDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_logDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ReadLogPageAsync_PaginatesNewestFirstAcrossMultipleChunksWithoutLossOrDuplication()
    {
        const string date = "20261225";
        var filePath = Path.Combine(_logDir, $"log-info-{date}.txt");
        var totalEntries = 1205;
        var expectedChronological = new List<string>(totalEntries);

        await using (var writer = new StreamWriter(filePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
        {
            for (var i = 1; i <= totalEntries; i++)
            {
                var line = $"2026-12-25 12:{(i / 60) % 60:D2}:{i % 60:D2}.123 +08:00 [INF] [抖小云测试账号][关注博主作品]-[中文博主名称_{i:D4}] 本次成功同步视频记录 #{i}";
                expectedChronological.Add(line);
                await writer.WriteLineAsync(line);
            }
        }

        var collectedNewestFirst = new List<string>();
        long? cursor = null;
        var pageCalls = 0;

        while (true)
        {
            var page = await _service.ReadLogPageAsync(_logDir, "info", date, limit: 500, beforeOffset: cursor);
            pageCalls++;

            Assert.True(page.FileExists);
            Assert.True(page.TotalBytes > 16 * 1024);
            collectedNewestFirst.AddRange(page.Items);

            if (!page.HasMore)
            {
                Assert.Null(page.NextCursor);
                break;
            }

            Assert.NotNull(page.NextCursor);
            if (cursor.HasValue)
            {
                Assert.True(page.NextCursor.Value < cursor.Value);
            }
            cursor = page.NextCursor;
        }

        Assert.Equal(3, pageCalls);
        Assert.Equal(totalEntries, collectedNewestFirst.Count);

        expectedChronological.Reverse();
        Assert.Equal(expectedChronological, collectedNewestFirst);
    }

    [Fact]
    public async Task ReadLogPageAsync_PreservesMultiLineExceptionStackTraceInForwardOrder()
    {
        const string date = "20261225";
        var filePath = Path.Combine(_logDir, $"log-error-{date}.txt");
        var content = string.Join("\r\n", new[]
        {
            "2026-12-25 10:00:01.000 +08:00 [ERR] 第一条错误",
            "System.InvalidOperationException: 磁盘已满",
            "   at dy.net.service.DouyinVideoService.Save()",
            "   at dy.net.job.DouyinBasicSyncJob.Execute()",
            "2026-12-25 10:00:02.000 +08:00 [ERR] 第二条单行错误",
            ""
        });
        await File.WriteAllTextAsync(filePath, content, Encoding.UTF8);

        var firstPage = await _service.ReadLogPageAsync(_logDir, "error", date, limit: 1);
        Assert.Single(firstPage.Items);
        Assert.Equal("2026-12-25 10:00:02.000 +08:00 [ERR] 第二条单行错误", firstPage.Items[0]);
        Assert.True(firstPage.HasMore);

        var secondPage = await _service.ReadLogPageAsync(_logDir, "error", date, limit: 1, beforeOffset: firstPage.NextCursor);
        Assert.Single(secondPage.Items);
        Assert.False(secondPage.HasMore);
        Assert.Equal(
            "2026-12-25 10:00:01.000 +08:00 [ERR] 第一条错误\n" +
            "System.InvalidOperationException: 磁盘已满\n" +
            "   at dy.net.service.DouyinVideoService.Save()\n" +
            "   at dy.net.job.DouyinBasicSyncJob.Execute()",
            secondPage.Items[0]);
    }

    [Fact]
    public async Task ReadLogPageAsync_HandlesMissingFileLeadingBlankLineAndOversizedSingleLine()
    {
        var missing = await _service.ReadLogPageAsync(_logDir, "debug", "20261224", limit: 500);
        Assert.False(missing.FileExists);
        Assert.Empty(missing.Items);
        Assert.False(missing.HasMore);

        const string date = "20261225";
        var filePath = Path.Combine(_logDir, $"log-debug-{date}.txt");
        var hugePayload = new string('中', 30000); // ~90 KB UTF-8 (> 64 KiB 单行上限)
        var raw = "\n2026-12-25 11:00:00.000 +08:00 [DBG] " + hugePayload + "\n";
        await File.WriteAllTextAsync(filePath, raw, new UTF8Encoding(false));

        var page = await _service.ReadLogPageAsync(_logDir, "debug", date, limit: 500);
        Assert.True(page.FileExists);
        Assert.Single(page.Items);
        Assert.StartsWith("2026-12-25 11:00:00.000 +08:00 [DBG] 中中中", page.Items[0]);
        Assert.EndsWith("[单行日志过长已截断]", page.Items[0]);
        Assert.DoesNotContain('\uFFFD', page.Items[0]);
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task LogsController_RejectsInvalidQueryParameters()
    {
        var controller = new LogsController(null, _service);

        var badTypeResult = await controller.GetLogPage("invalid", "20261225");
        var ok1 = Assert.IsType<OkObjectResult>(badTypeResult);
        Assert.Equal(ResponseCode.ServerError, Assert.IsType<DouyinApiResponse<object>>(ok1.Value).Code);

        var badDateResult = await controller.GetLogPage("info", "../20261225");
        var ok2 = Assert.IsType<OkObjectResult>(badDateResult);
        Assert.Equal(ResponseCode.ServerError, Assert.IsType<DouyinApiResponse<object>>(ok2.Value).Code);
    }
}
