using System.ComponentModel.DataAnnotations;

namespace dy.net.model.dto
{
    public class LogFileInfoDto
    {
        /// <summary>
        /// 日志类型（info/debug/error）
        /// </summary>
        public string Type { get; set; }

        /// <summary>
        /// 日志日期（格式：20251203）
        /// </summary>
        public string Date { get; set; }

        /// <summary>
        /// 完整文件名
        /// </summary>
        public string FileName { get; set; }

        /// <summary>
        /// 文件字节大小
        /// </summary>
        public long FileSize { get; set; }
    }

    public class LogPageDto
    {
        /// <summary>
        /// 当前页日志条目（按时间倒序：最新在前；单条多行异常内部保持正常从上到下顺序）
        /// </summary>
        public List<string> Items { get; set; } = new List<string>();

        /// <summary>
        /// 下一页（更早日志）的字节游标；无更多数据时为 null
        /// </summary>
        public long? NextCursor { get; set; }

        /// <summary>
        /// 是否还有更早的日志可加载
        /// </summary>
        public bool HasMore { get; set; }

        /// <summary>
        /// 日志文件当前总字节数
        /// </summary>
        public long TotalBytes { get; set; }

        /// <summary>
        /// 当日该级别日志文件是否存在
        /// </summary>
        public bool FileExists { get; set; }
    }

    public class LogContentRequest
    {
        /// <summary>
        /// 日志类型
        /// </summary>
        [Required]
        public string Type { get; set; }

        /// <summary>
        /// 日志日期
        /// </summary>
        [Required]
        public string Date { get; set; }
    }
}
