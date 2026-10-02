using System.IO;
using System.Runtime.InteropServices;

namespace ImageViewer.Helpers;

/// <summary>同じディレクトリ直下の画像を自然順で列挙します。</summary>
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
