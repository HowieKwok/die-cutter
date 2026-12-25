using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Plugin.FastDefectCoat.Views
{
    /// <summary>
    /// 分类结果独立窗口。
    /// 左侧结果表格，右侧显示选中缺陷的截图与分类命中规则。
    /// </summary>
    public partial class ClassifyResultWindow : Window
    {
        public ClassifyResultWindow()
        {
            // 令牌字典必须挂在窗口自身：本应用没有 WPF Application 对象，缺这一步 DynamicResource 会静默回退。
            Frame_UI.Wpf.ThemeScope.Ensure(this);
            InitializeComponent();
        }

        /// <summary>关闭按钮事件，只关闭窗口，不释放检测结果对象。</summary>
        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        // ------------------------------------------------------------------
        // 缺陷小图预览
        // ------------------------------------------------------------------

        private void ResultGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            NgDefectResult result = ResultGrid.SelectedItem as NgDefectResult;
            if (result == null)
            {
                PreviewImage.Source = null;
                PreviewInfoTextBlock.Text = "未选择缺陷。";
                PreviewHitRuleTextBlock.Text = "";
                return;
            }

            PreviewInfoTextBlock.Text = string.Format(
                "缺陷 #{0}：{1}   来源 {2}   极性 {3}",
                result.Index, result.ClassName, result.Source, result.Polarity);
            PreviewHitRuleTextBlock.Text = result.HitRule;
            PreviewImage.Source = BuildAnnotatedPreview(result);
        }

        /// <summary>把缺陷小图转成带标注的 BitmapImage（类别/序号画在图上）。</summary>
        private static BitmapImage BuildAnnotatedPreview(NgDefectResult result)
        {
            try
            {
                using (Bitmap bitmap = CropToBitmap(result))
                {
                    if (bitmap == null)
                        return null;
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        string text = string.Format("{0}  #{1}",
                            result.ClassName, result.Index);
                        using (Font font = new Font("Microsoft YaHei", 18f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel))
                        using (Brush backBrush = new SolidBrush(Color.FromArgb(160, 0, 0, 0)))
                        using (Brush textBrush = new SolidBrush(Color.FromArgb(255, 255, 80, 80)))
                        {
                            SizeF size = g.MeasureString(text, font);
                            float w = size.Width + 12f;
                            float h = size.Height + 8f;
                            g.FillRectangle(backBrush, 0f, 0f, w, h);
                            g.DrawString(text, font, textBrush, 6f, 4f);
                        }
                    }

                    using (MemoryStream stream = new MemoryStream())
                    {
                        bitmap.Save(stream, ImageFormat.Png);
                        stream.Position = 0;
                        BitmapImage image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.StreamSource = stream;
                        image.EndInit();
                        image.Freeze();
                        return image;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把结果对象的 HALCON 小图转成 System.Drawing.Bitmap（RGB）。只读借用，不释放候选小图。</summary>
        private static unsafe Bitmap CropToBitmap(NgDefectResult result)
        {
            if (result == null || result.CropImage == null || !result.CropImage.IsInitialized())
                return null;

            HImage image = result.CropImage as HImage;
            bool owns = false;
            try
            {
                if (image == null)
                {
                    image = new HImage(result.CropImage);
                    owns = true;
                }
                if (image.CountChannels().I == 1)
                {
                    HImage three = image.Compose3(image, image);
                    if (owns) image.Dispose();
                    image = three;
                    owns = true;
                }
                if (!string.Equals(image.GetImageType().S, "byte", StringComparison.OrdinalIgnoreCase))
                {
                    HImage byteImage = image.ConvertImageType("byte");
                    if (owns) image.Dispose();
                    image = byteImage;
                    owns = true;
                }

                int width;
                int height;
                IntPtr red;
                IntPtr green;
                IntPtr blue;
                string type;
                image.GetImagePointer3(out red, out green, out blue, out type, out width, out height);

                Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                byte* rp = (byte*)red;
                byte* gp = (byte*)green;
                byte* bp = (byte*)blue;
                byte* dst = (byte*)data.Scan0;
                int stride = data.Stride;
                for (int y = 0; y < height; y++)
                {
                    byte* row = dst + y * stride;
                    int srcRow = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        int p = srcRow + x;
                        row[x * 3] = rp[p];
                        row[x * 3 + 1] = gp[p];
                        row[x * 3 + 2] = bp[p];
                    }
                }
                bitmap.UnlockBits(data);
                return bitmap;
            }
            finally
            {
                if (owns) image?.Dispose();
            }
        }


    }
}
