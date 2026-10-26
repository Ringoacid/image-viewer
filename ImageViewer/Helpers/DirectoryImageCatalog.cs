using System.IO;
using System.Runtime.InteropServices;

namespace ImageViewer.Helpers;

/// <summary>同じディレクトリ直下の画像を自然順で列挙し、必要に応じてエクスプローラーの表示順に並べ替えます。</summary>
public static class DirectoryImageCatalog
{
    public static IReadOnlyList<string> Extensions { get; } = Array.AsReadOnly(new[]
    {
        ".jpg", ".jpeg", ".jpe", ".png", ".bmp", ".dib", ".gif", ".tiff", ".tif",
        ".webp", ".jp2", ".pbm", ".pgm", ".ppm", ".pxm", ".pnm", ".pfm", ".sr",
        ".ras", ".exr", ".hdr", ".pic"
    });
    private static readonly HashSet<string> ExtensionSet = new(Extensions, StringComparer.OrdinalIgnoreCase);
    public static bool IsSupported(string path) => ExtensionSet.Contains(Path.GetExtension(path));
    public static string[] Read(string directory) => Directory
        .EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
        .Where(IsSupported).Select(Path.GetFullPath)
        .OrderBy(path => Path.GetFileName(path), NaturalFileNameComparer.Instance).ToArray();

    /// <summary>
    /// <see cref="Read"/> の結果を、エクスプローラーで表示されている順に並べ替えます。
    /// エクスプローラーに表示されていない画像（隠しファイルや後から追加したファイル）は、自然順のまま末尾に置きます。
    /// </summary>
    public static string[] ApplyViewOrder(string[] paths, IReadOnlyList<string>? viewOrder)
    {
        if (viewOrder is null || viewOrder.Count == 0) return paths;
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in viewOrder) ranks.TryAdd(Path.GetFullPath(path), ranks.Count);
        // OrderBy は安定なので、順位のないファイルは自然順を保ちます。
        return paths.OrderBy(path => ranks.TryGetValue(path, out int rank) ? rank : int.MaxValue).ToArray();
    }

    /// <summary>
    /// 検索結果やライブラリのように複数のフォルダーにまたがる窓の項目から、対応する画像だけを表示順のまま返します。
    /// </summary>
    public static string[] FromView(IReadOnlyList<string> viewOrder) =>
        viewOrder.Where(IsSupported).Select(Path.GetFullPath).ToArray();

    private sealed class NaturalFileNameComparer : IComparer<string>
    {
        public static readonly NaturalFileNameComparer Instance = new();
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StrCmpLogicalW(string left, string right);
        public int Compare(string? left, string? right)
        {
            if (left is null || right is null) return StringComparer.OrdinalIgnoreCase.Compare(left, right);
            int result = StrCmpLogicalW(left, right);
            return result != 0 ? result : StringComparer.Ordinal.Compare(left, right);
        }
    }
}
