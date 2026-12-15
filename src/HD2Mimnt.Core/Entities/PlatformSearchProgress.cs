namespace HD2Mimnt.Core.Entities;

/// <summary>平台目录检索的读取进度：已读取页数与总页数（均从 1 开始）。</summary>
public sealed record PlatformSearchProgress(int CurrentPage, int TotalPages);
