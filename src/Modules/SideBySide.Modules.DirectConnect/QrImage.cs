using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;

namespace SideBySide.Modules.DirectConnect;

/// <summary>QR 코드 그림. 다크 테마에서도 휴대폰이 읽도록 항상 흰 바탕에 검은 점이다.</summary>
internal static class QrImage
{
    /// <summary>점 배열 (true = 검정). 둘레 4칸의 여백을 포함한다.</summary>
    public static bool[,] Encode(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        var modules = new bool[rows.Count, rows.Count];
        for (var y = 0; y < rows.Count; y++)
        {
            for (var x = 0; x < rows.Count; x++) modules[y, x] = rows[y][x];
        }

        return modules;
    }

    public static ImageSource Create(string text)
    {
        const int scale = 8;
        var modules = Encode(text);
        var size = modules.GetLength(0) * scale;
        var pixels = new byte[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++) pixels[y * size + x] = modules[y / scale, x / scale] ? (byte)0 : (byte)255;
        }

        var image = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
        image.Freeze();
        return image;
    }
}
