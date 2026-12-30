using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Frame_UI.WinForms
{
    /// <summary>
    /// WinForm 主窗口的合并标题栏：程序图标 + 标题 + 内容区（菜单）+ 最小化/最大化/关闭按钮。
    ///
    /// 用于去掉原生边框后的主窗体顶栏，外观与 WPF 的 Chrome.xaml 标题栏一致（36px、PanelDeep 底）。
    /// 窗口按钮与 ContentHost 相互独立：业务禁用菜单时不会波及窗口按钮。
    /// 配色由 WinFormsThemeApplier 统一调用 ApplyTheme 下发，深/浅主题切换自动跟随。
    /// </summary>
    public sealed class WinFormsTitleBar : Panel
    {
        public const int BarHeight = 36;

        private const int CaptionButtonWidth = 46;
        private const int IconSide = 18;
        private const int LeftPadding = 12;
        private const int IconGap = 8;
        private const int TitleRightPadding = 10;

        private const int WmNcLButtonDown = 0xA1;
        private const int HtCaption = 0x2;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        private readonly Panel contentHost;
        private readonly Button btnMinimize;
        private readonly Button btnMaximize;
        private readonly Button btnClose;

        private string title = string.Empty;
        private Image icon;
        private Font titleFont;
        private Color titleColor = Color.Empty;
        private Color borderColor = Color.Empty;
        private int leftAreaWidth;
        private Form hookedForm;

        private enum CaptionGlyph
        {
            Minimize,
            Maximize,
            Close
        }

        public WinFormsTitleBar()
        {
            SetStyle(ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);

            Height = BarHeight;

            contentHost = new Panel
            {
                Name = "TitleBarContentHost",
                Location = new Point(0, 0)
            };
            Controls.Add(contentHost);

            // 三个按钮顺序与视觉一致：最小化 | 最大化/还原 | 关闭（手动布局，不依赖 Dock 的 z-order）
            btnMinimize = CreateCaptionButton(CaptionGlyph.Minimize, "最小化", MinimizeOwner);
            btnMaximize = CreateCaptionButton(CaptionGlyph.Maximize, "最大化", ToggleMaximize);
            btnClose = CreateCaptionButton(CaptionGlyph.Close, "关闭", CloseOwner);
            Controls.Add(btnMinimize);
            Controls.Add(btnMaximize);
            Controls.Add(btnClose);

            // 未接样式钩子（设计器/测试替身）时的兜底外观；FormStylingHook 接线后会再次下发
            ApplyTheme();
        }

        /// <summary>菜单等内容宿主：调用方把 Dock=Fill 的内容控件（如 MenuStrip）放进来，占据标题与窗口按钮之间的区域。</summary>
        public Panel ContentHost
        {
            get { return contentHost; }
        }

        /// <summary>标题文字；随 Form.Text 变化由调用方同步。</summary>
        public string Title
        {
            get { return title; }
            set
            {
                string next = value ?? string.Empty;
                if (title == next) return;
                title = next;
                UpdateLeftAreaWidth();
                Invalidate();
            }
        }

        /// <summary>标题左侧的程序图标（可空）。</summary>
        public Image Icon
        {
            get { return icon; }
            set
            {
                if (ReferenceEquals(icon, value)) return;
                icon = value;
                UpdateLeftAreaWidth();
                Invalidate();
            }
        }

        /// <summary>按当前主题令牌重刷标题栏与窗口按钮的配色。由 WinFormsThemeApplier 调用。</summary>
        public void ApplyTheme()
        {
            UiTokens tokens = ThemeService.Current;
            BackColor = ColorBridge.PanelDeep;
            contentHost.BackColor = ColorBridge.PanelDeep;
            titleColor = ColorBridge.AccentPrimary;
            borderColor = ColorBridge.LineSubtle;

            Font nextTitleFont = new Font(tokens.FontFamily, tokens.FontSizeBody, FontStyle.Regular);
            Font oldTitleFont = titleFont;
            titleFont = nextTitleFont;

            StyleCaptionButton(btnMinimize, ColorBridge.TextPrimary);
            StyleCaptionButton(btnMaximize, ColorBridge.TextPrimary);
            StyleCaptionButton(btnClose, ColorBridge.StateFail);

            if (oldTitleFont != null) oldTitleFont.Dispose();

            UpdateLeftAreaWidth();
            UpdateMaximizeGlyph();
            Invalidate(true);
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);

            // 构造期设置 Height / Add 控件都会触发布局，此时按钮尚未创建完
            if (contentHost == null || btnMinimize == null || btnMaximize == null || btnClose == null) return;

            int height = ClientSize.Height;
            int buttonsWidth = CaptionButtonWidth * 3;
            int contentX = Math.Min(leftAreaWidth, Math.Max(0, ClientSize.Width - buttonsWidth));
            int contentWidth = Math.Max(0, ClientSize.Width - buttonsWidth - contentX);
            contentHost.Bounds = new Rectangle(contentX, 0, contentWidth, height);

            btnMinimize.Bounds = new Rectangle(ClientSize.Width - buttonsWidth, 0, CaptionButtonWidth, height);
            btnMaximize.Bounds = new Rectangle(ClientSize.Width - CaptionButtonWidth * 2, 0, CaptionButtonWidth, height);
            btnClose.Bounds = new Rectangle(ClientSize.Width - CaptionButtonWidth, 0, CaptionButtonWidth, height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            Graphics g = e.Graphics;
            int x = LeftPadding;
            if (icon != null)
            {
                InterpolationMode oldMode = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(icon, new Rectangle(x, (ClientSize.Height - IconSide) / 2, IconSide, IconSide));
                g.InterpolationMode = oldMode;
                x += IconSide + IconGap;
            }

            if (titleFont != null && title.Length > 0)
            {
                Rectangle textRect = new Rectangle(x, 0, Math.Max(0, leftAreaWidth - x - TitleRightPadding), ClientSize.Height);
                TextRenderer.DrawText(g, title, titleFont, textRect, titleColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            // 底边分隔线：与下方内容区分界
            using (Pen pen = new Pen(borderColor))
            {
                g.DrawLine(pen, 0, ClientSize.Height - 1, ClientSize.Width, ClientSize.Height - 1);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            // 双击标题区切换最大化/还原；单击拖动窗口（最大化时由系统先还原再跟随拖动）
            if (e.Clicks >= 2)
            {
                ToggleMaximize();
                return;
            }

            Form form = FindForm();
            if (form == null) return;
            ReleaseCapture();
            SendMessage(form.Handle, WmNcLButtonDown, HtCaption, 0);
        }

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            AttachOwnerForm(FindForm());
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Designer 里先挂到 TableLayoutPanel、后挂到 Form，ParentChanged 时还找不到窗体；句柄创建后再接一次
            AttachOwnerForm(FindForm());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                AttachOwnerForm(null);
                if (titleFont != null) { titleFont.Dispose(); titleFont = null; }
            }
            base.Dispose(disposing);
        }

        private Button CreateCaptionButton(CaptionGlyph glyph, string accessibleName, Action onClick)
        {
            Button button = new Button
            {
                AccessibleName = accessibleName,
                FlatStyle = FlatStyle.Flat,
                TabStop = false,
                Cursor = Cursors.Default,
                Tag = glyph
            };
            button.FlatAppearance.BorderSize = 0;
            button.Click += delegate { onClick(); };
            // 字形自绘：字符字形（如 □）在雅黑 GDI 下可能缺字画成空白
            button.Paint += OnCaptionButtonPaint;
            return button;
        }

        private void OnCaptionButtonPaint(object sender, PaintEventArgs e)
        {
            Button button = sender as Button;
            if (button == null) return;
            CaptionGlyph glyph = button.Tag is CaptionGlyph ? (CaptionGlyph)button.Tag : CaptionGlyph.Close;
            int cx = button.ClientSize.Width / 2;
            int cy = button.ClientSize.Height / 2;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen pen = new Pen(button.ForeColor, 1.2f))
            {
                if (glyph == CaptionGlyph.Minimize)
                {
                    e.Graphics.DrawLine(pen, cx - 5, cy, cx + 5, cy);
                }
                else if (glyph == CaptionGlyph.Maximize)
                {
                    Form owner = FindForm() ?? hookedForm;
                    bool maximized = owner != null && owner.WindowState == FormWindowState.Maximized;
                    if (!maximized)
                    {
                        e.Graphics.DrawRectangle(pen, cx - 5, cy - 5, 10, 10);
                    }
                    else
                    {
                        // 还原：前后两个错位方框
                        e.Graphics.DrawLines(pen, new Point[]
                        {
                            new Point(cx - 3, cy - 2), new Point(cx - 3, cy - 5),
                            new Point(cx + 5, cy - 5), new Point(cx + 5, cy + 3),
                            new Point(cx + 2, cy + 3)
                        });
                        e.Graphics.DrawRectangle(pen, cx - 5, cy - 2, 7, 7);
                    }
                }
                else
                {
                    e.Graphics.DrawLine(pen, cx - 5, cy - 5, cx + 5, cy + 5);
                    e.Graphics.DrawLine(pen, cx + 5, cy - 5, cx - 5, cy + 5);
                }
            }
        }

        private void StyleCaptionButton(Button button, Color foreColor)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            button.BackColor = ColorBridge.PanelDeep;
            button.ForeColor = foreColor;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = ColorBridge.ToColor(ThemeService.Current.ButtonHoverBg);
            button.FlatAppearance.MouseDownBackColor = ColorBridge.ToColor(ThemeService.Current.SelectionBg);
            button.Invalidate();
        }

        private void UpdateLeftAreaWidth()
        {
            int width = LeftPadding;
            if (icon != null) width += IconSide + IconGap;
            if (titleFont != null && title.Length > 0)
            {
                width += TextRenderer.MeasureText(title, titleFont).Width;
            }
            width += TitleRightPadding;
            if (leftAreaWidth == width) return;
            leftAreaWidth = width;
            PerformLayout();
            Invalidate();
        }

        private void AttachOwnerForm(Form form)
        {
            if (hookedForm == form) return;
            if (hookedForm != null) hookedForm.Resize -= OnOwnerFormResize;
            hookedForm = form;
            if (hookedForm != null) hookedForm.Resize += OnOwnerFormResize;
            UpdateMaximizeGlyph();
        }

        private void OnOwnerFormResize(object sender, EventArgs e)
        {
            UpdateMaximizeGlyph();
        }

        private void UpdateMaximizeGlyph()
        {
            Form owner = FindForm() ?? hookedForm;
            bool maximized = owner != null && owner.WindowState == FormWindowState.Maximized;
            btnMaximize.AccessibleName = maximized ? "还原" : "最大化";
            btnMaximize.Invalidate();
        }

        private void MinimizeOwner()
        {
            Form form = FindForm();
            if (form != null) form.WindowState = FormWindowState.Minimized;
        }

        private void ToggleMaximize()
        {
            Form form = FindForm();
            if (form == null) return;
            form.WindowState = form.WindowState == FormWindowState.Maximized
                ? FormWindowState.Normal
                : FormWindowState.Maximized;
        }

        private void CloseOwner()
        {
            Form form = FindForm();
            if (form != null) form.Close();
        }
    }
}
