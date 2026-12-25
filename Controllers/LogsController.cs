using dy.net.model.dto;
using dy.net.service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dy.net.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    public class LogsController : ControllerBase
    {
        private readonly IWebHostEnvironment webHostEnvironment;
        private readonly LogInfoService logInfoService;

        public LogsController(IWebHostEnvironment webHostEnvironment, LogInfoService logInfoService)
        {
            this.webHostEnvironment = webHostEnvironment;
            this.logInfoService = logInfoService;
        }

        private string GetLogDirectory()
        {
            return logInfoService.ResolveLogDirectory(webHostEnvironment?.IsDevelopment() == true);
        }

        /// <summary>
        /// 按文件尾部逆序流式分页读取日志（默认最新 500 条），避免一次性读取与渲染数 MB 大日志导致卡死。
        /// </summary>
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [HttpGet("/api/logs/page/{type}/{date}")]
        public async Task<IActionResult> GetLogPage(
            [FromRoute] string type,
            [FromRoute] string date,
            [FromQuery] int limit = LogInfoService.DefaultPageLimit,
            [FromQuery] long? cursor = null,
            CancellationToken cancellationToken = default)
        {
            DisableClientCache();

            try
            {
                var page = await logInfoService.ReadLogPageAsync(
                    GetLogDirectory(),
                    type,
                    date,
                    limit,
                    cursor,
                    cancellationToken);
                return ApiResult.Success(page);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new EmptyResult();
            }
            catch (ArgumentException ex)
            {
                return ApiResult.Fail(ex.Message);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(
                    ex,
                    "分页读取日志失败，Type={Type}, Date={Date}, Cursor={Cursor}",
                    type,
                    date,
                    cursor);
                return ApiResult.Fail("读取日志失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 兼容旧版调用：仅返回最新 500 条文本，不再缓冲 4 MiB 大字符串进大对象堆。
        /// </summary>
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [HttpGet("/api/logs/GetLog/{type}/{date}")]
        public async Task<IActionResult> GetLog(
            [FromRoute] string type,
            [FromRoute] string date,
            CancellationToken cancellationToken = default)
        {
            DisableClientCache();

            try
            {
                var page = await logInfoService.ReadLogPageAsync(
                    GetLogDirectory(),
                    type,
                    date,
                    LogInfoService.DefaultPageLimit,
                    null,
                    cancellationToken);

                if (!page.FileExists)
                {
                    return ApiResult.Success<string>($"{date}，没有发现{type}的日志");
                }

                // 兼容旧版前端 split('\n').reverse() 的预期顺序：旧接口返回正序最新 500 条
                var chronologicalItems = page.Items.AsEnumerable().Reverse();
                var content = string.Join(Environment.NewLine, chronologicalItems);
                if (page.HasMore)
                {
                    content = $"[仅显示最新 {page.Items.Count} 条日志，完整日志请下载原文件]"
                              + Environment.NewLine
                              + content;
                }

                return ApiResult.Success<string>(content);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new EmptyResult();
            }
            catch (ArgumentException ex)
            {
                return ApiResult.Fail(ex.Message);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(
                    ex,
                    "读取日志失败，Type={Type}, Date={Date}",
                    type,
                    date);

                return ApiResult.Fail("读取日志失败：" + ex.Message);
            }
        }

        private void DisableClientCache()
        {
            if (Response?.Headers == null)
            {
                return;
            }

            Response.Headers["Cache-Control"] =
                "no-store, no-cache, must-revalidate, max-age=0";
            Response.Headers["Pragma"] = "no-cache";
            Response.Headers["Expires"] = "0";
        }

        /// <summary>
        /// 获取最近10天的日志文件列表
        /// </summary>
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [HttpGet("/api/logs/list")]
        public IActionResult GetLogFiles()
        {
            DisableClientCache();

            try
            {
                var files = logInfoService.GetLogFiles(GetLogDirectory());
                return ApiResult.Success(files);
            }
            catch (Exception ex)
            {
                return ApiResult.Fail("获取日志列表失败," + ex.Message);
            }
        }

        /// <summary>
        /// 流式下载完整原始日志文件
        /// </summary>
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [HttpGet("/api/logs/content")]
        public IActionResult GetLogContent([FromQuery] LogContentRequest request)
        {
            DisableClientCache();

            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            try
            {
                var stream = logInfoService.GetLogFileStream(GetLogDirectory(), request.Type, request.Date);
                return File(stream, "text/plain; charset=utf-8", $"log-{request.Type}-{request.Date}.txt");
            }
            catch (FileNotFoundException ex)
            {
                return NotFound(new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "读取日志文件失败", error = ex.Message });
            }
        }
    }
}
