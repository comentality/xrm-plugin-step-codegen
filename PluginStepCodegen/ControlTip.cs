using System;
using System.Drawing;
using System.Windows.Forms;

namespace PluginStepCodegen
{
    /// <summary>
    /// The <see cref="CellTips"/> behaviour for a single control: the same short rest, shown
    /// under the pointer by hand, and shown while XrmToolBox is not the active window. The text
    /// is asked for when the tip is about to show, so it is never older than the control.
    /// </summary>
    public sealed class ControlTip
    {
        private readonly Control _control;
        private readonly Func<string> _text;
        private readonly ToolTip _tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
        private readonly Timer _rest = new Timer { Interval = CellTips.RestMs };
        private bool _showing;

        public ControlTip(Control control, Func<string> text)
        {
            _control = control;
            _text = text;
            control.MouseEnter += (s, e) => _rest.Start();
            control.MouseLeave += (s, e) => Hide();
            control.MouseDown += (s, e) => Hide();
            control.Disposed += (s, e) =>
            {
                _rest.Dispose();
                _tip.Dispose();
            };
            _rest.Tick += (s, e) => Show();
        }

        private void Show()
        {
            _rest.Stop();
            if (_control.IsDisposed || !_control.IsHandleCreated)
            {
                return;
            }

            var at = _control.PointToClient(Cursor.Position);
            if (!_control.ClientRectangle.Contains(at))
            {
                return;
            }

            var text = _text();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _tip.Show(text, _control, at.X, at.Y + CellTips.Drop, 30000);
            _showing = true;
        }

        private void Hide()
        {
            _rest.Stop();
            if (_showing)
            {
                _tip.Hide(_control);
                _showing = false;
            }
        }
    }

    /// <summary>
    /// A one-line status label that ends in an ellipsis when it runs out of room and says
    /// whether it did. A stock Label with AutoEllipsis pops its own tooltip of the whole text
    /// the moment the pointer arrives, which would sit on top of a <see cref="ControlTip"/>; this
    /// one draws the ellipsis itself and leaves the tip to whoever attached one.
    /// </summary>
    public class StatusLabel : Label
    {
        private const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;

        public StatusLabel()
        {
            AutoEllipsis = false;
        }

        /// <summary>Whether the text is wider than the label, and so ends in an ellipsis.</summary>
        public bool CutShort
        {
            get
            {
                return TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue),
                    Flags & ~TextFormatFlags.EndEllipsis).Width > ClientSize.Width;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle,
                Enabled ? ForeColor : SystemColors.GrayText, Flags);
        }
    }
}
