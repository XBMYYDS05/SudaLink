using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SudaLink;

internal sealed record CampusTheme(string Key, string Name, string Landmark, string Accent, string Night, string Day, BitmapSource Art, BitmapSource Foreground)
{
    // 两张四联画按相同象限配对，各自按原始像素尺寸裁切，排除中心接缝。
    private static BitmapSource[] LoadTiles(string file)
    {
        var sheet = new BitmapImage();
        sheet.BeginInit();
        sheet.CacheOption = BitmapCacheOption.OnLoad;
        sheet.UriSource = new Uri($"pack://application:,,,/Assets/{file}", UriKind.Absolute);
        sheet.EndInit();
        sheet.Freeze();
        int w = sheet.PixelWidth / 2, h = sheet.PixelHeight / 2;
        BitmapSource Tile(int x, int y)
        {
            var part = new CroppedBitmap(sheet, new Int32Rect(x*w+3, y*h+3, w-6, h-6));
            part.Freeze();
            return part;
        }
        return [Tile(0,0), Tile(1,0), Tile(0,1), Tile(1,1)];
    }

    public static CampusTheme[] Load()
    {
        var art = LoadTiles("Campuses.png");
        var ground = LoadTiles("Foregrounds.png");
        return [
            new("Dushu", "独墅湖", "炳麟图书馆", "#4457B1", "#121D38", "#EFF2FC", art[0], ground[0]),
            new("Tianci", "天赐庄", "钟楼", "#10725D", "#0F2928", "#ECF6F0", art[1], ground[1]),
            new("Yangcheng", "阳澄湖", "湖畔教学楼", "#9C4B23", "#302329", "#FCF3EB", art[2], ground[2]),
            new("Future", "未来", "东吴门", "#6B4DB5", "#201F39", "#F4F1FC", art[3], ground[3])
        ];
    }

    public static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
