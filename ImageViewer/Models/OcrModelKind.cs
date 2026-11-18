namespace ImageViewer.Models;

/// <summary>文字認識に利用できるモデル。</summary>
public enum OcrModelKind
{
    Small,
    Tiny,
    Medium,
    PaddleOcrVl16Q4,
}

/// <summary>モデルの選択肢に表示する名前と、注意を示すラベル。</summary>
public sealed record OcrModelOption(OcrModelKind Kind, string Name, string? Badge = null)
{
    public static IReadOnlyList<OcrModelOption> All { get; } =
    [
        new(OcrModelKind.Small, "PP-OCRv6 small"),
        new(OcrModelKind.Tiny, "PP-OCRv6 tiny", "日本語非対応"),
        new(OcrModelKind.Medium, "PP-OCRv6 medium"),
        new(OcrModelKind.PaddleOcrVl16Q4, "PaddleOCR-VL-1.6"),
    ];
}
