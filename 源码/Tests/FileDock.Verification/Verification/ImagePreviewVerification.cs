using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FileDockDemo;

// A recycled row must never leave the previous tooltip's Opened handler attached: it
// would run against a released thumbnail, a null _tip field and a disposed token.
internal static class ImagePreviewVerification
{
    internal static async Task Run(string directory, Action<bool, string> check)
    {
        string imagePath = Path.Combine(directory, "hover-preview.png");
        using (var bitmap = new System.Drawing.Bitmap(24, 16))
        {
            for (int x = 0; x < bitmap.Width; x++)
                for (int y = 0; y < bitmap.Height; y++) bitmap.SetPixel(x, y, System.Drawing.Color.OrangeRed);
            bitmap.Save(imagePath, System.Drawing.Imaging.ImageFormat.Png);
        }

        var row = new ListBoxItem();
        var thumb = new EntryThumbnail();
        row.Content = thumb;
        var list = new ListBox { Width = 220, Height = 90 };
        list.Items.Add(row);
        var host = new Window
        {
            Content = list, Width = 260, Height = 140, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
        };
        try
        {
            host.Show();
            list.UpdateLayout();
            thumb.DataContext = new EntryView { Path = imagePath, DisplayName = "悬停预览", Kind = "图片" };
            list.UpdateLayout();

            var tip = row.ToolTip as ToolTip;
            check(tip != null, "An image row installs its hover preview tooltip");
            if (tip == null) return;

            tip.IsOpen = true;
            bool openedWork = tip.Content is TextBlock loading && loading.Text.Contains("正在加载预览", StringComparison.Ordinal);
            check(openedWork, "Opening the hover tooltip starts the preview request");

            // Recycle the row while the preview is still in flight.
            thumb.DataContext = null;
            tip.IsOpen = true;
            check(tip.Content == null,
                "Releasing a recycled row detaches the previous tooltip handlers instead of restarting work");
            tip.IsOpen = false;

            await Task.Delay(400);
            check(tip.Content == null,
                "A preview finishing after release leaves the recycled tooltip untouched");
        }
        finally { host.Close(); }
    }
}
