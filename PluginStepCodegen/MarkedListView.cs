using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PluginStepCodegen
{
    /// <summary>One kind of mark a <see cref="MarkedListView"/> paints, and the rows that wear it.</summary>
    public class RowMark
    {
        public Image Image;
        public Func<ListViewItem, bool> Applies;
    }

    /// <summary>
    /// A details-view list that can paint small marks just after a row's text, in the first
    /// column, on the rows a predicate picks out. A ListView's own image goes before the text
    /// and indents every row to make room for it; a mark that follows the name, on the rows
    /// that have earned one and nowhere else, has to be painted by hand - after the control has
    /// painted itself, so selection and hover draw under it rather than over it.
    ///
    /// A row can earn more than one. They follow the name in the order they are listed here,
    /// each after the last, and a row whose name leaves no room for one shows as many as fit.
    /// </summary>
    public class MarkedListView : ListView
    {
        private const int WmPaint = 0x000F;

        /// <summary>The kinds of mark, in the order they follow the name.</summary>
        public List<RowMark> Marks { get; } = new List<RowMark>();

        protected override void WndProc(ref Message m)
        {
            if (TagMessage(ref m))
            {
                return;
            }

            base.WndProc(ref m);

            if (m.Msg == WmPaint && View == View.Details && Columns.Count > 0 && Items.Count > 0 && !IsDisposed)
            {
                if (Marks.Count > 0)
                {
                    PaintMarks();
                }

                // After the marks, so a tag over a row's mark covers it rather than the reverse.
                PaintTags();
            }

            AfterTagMessage(ref m);
        }

        /// <summary>
        /// How wide the first column has to be for every row's marks to fit after its name, or
        /// 0 if no row wears one. A column sized to its text alone would leave the marks no room,
        /// and <see cref="PaintMarks"/> leaves out a mark that does not fit rather than spill it.
        /// </summary>
        public int MarkedWidth()
        {
            var widest = 0;
            if (Marks.Count == 0 || Columns.Count == 0 || !IsHandleCreated)
            {
                return widest;
            }

            foreach (ListViewItem item in Items)
            {
                var marks = 0;
                var count = 0;
                foreach (var mark in Marks)
                {
                    if (mark.Image == null || mark.Applies == null || !mark.Applies(item))
                    {
                        continue;
                    }

                    marks += mark.Image.Width;
                    count++;
                }

                if (count == 0)
                {
                    continue;
                }

                var indent = item.GetBounds(ItemBoundsPortion.Label).Left - item.GetBounds(ItemBoundsPortion.Entire).Left;
                var text = TextRenderer.MeasureText(item.Text, item.Font, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

                // The same arithmetic PaintMarks lays them out by: two pixels before the glyphs,
                // one between marks, and two clear of the cell's edge after the last.
                widest = Math.Max(widest, indent + 2 + text + marks + (count - 1) + 2);
            }

            return widest;
        }

        private void PaintMarks()
        {
            var client = ClientRectangle;
            using (var g = Graphics.FromHwnd(Handle))
            {
                foreach (ListViewItem item in Items)
                {
                    // Where the text is drawn: the first column from the checkbox on, which
                    // is where a ListView starts the label.
                    var label = item.GetBounds(ItemBoundsPortion.Label);
                    if (label.Bottom <= client.Top || label.Top >= client.Bottom)
                    {
                        continue;
                    }

                    int? x = null;
                    var cellRight = item.GetBounds(ItemBoundsPortion.Entire).Left + Columns[0].Width;
                    foreach (var mark in Marks)
                    {
                        if (mark.Image == null || mark.Applies == null || !mark.Applies(item))
                        {
                            continue;
                        }

                        if (x == null)
                        {
                            var width = TextRenderer.MeasureText(g, item.Text, item.Font,
                                new Size(int.MaxValue, label.Height),
                                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

                            // The label has a couple of pixels of its own before the glyphs
                            // start; the mark touches the last one.
                            x = label.Left + 2 + width;
                        }

                        // Only inside the column: a name long enough to be cut short with an
                        // ellipsis has no room after it, and the mark must not walk into the
                        // next cell.
                        if (x.Value + mark.Image.Width > cellRight - 2)
                        {
                            break;
                        }

                        // Sits up like a superscript, its top clear of the capitals and its
                        // bottom about level with the lower-case letters' tops. Three pixels
                        // above the row is into the row above, which is blank there; on the
                        // first row it is under the header, and that is accepted.
                        g.DrawImageUnscaled(mark.Image, x.Value, label.Top - 3);
                        x += mark.Image.Width + 1;
                    }
                }
            }
        }

        // ===== The edge tag: rows wearing one mark, scrolled out of sight =====

        private const int WmSize = 0x0005;
        private const int WmSetCursor = 0x0020;
        private const int WmKeyDown = 0x0100;
        private const int WmVScroll = 0x0115;
        private const int WmMouseWheel = 0x020A;
        private const int WmLButtonDown = 0x0201;
        private const int WmLButtonDblClk = 0x0203;
        private const int WmReflectNotify = 0x204E;
        private const int LvmGetHeader = 0x101F;
        private const int LvmScroll = 0x1014;
        private const int LvnEndScroll = -181;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        /// <summary>
        /// The mark whose rows get a tag at the edge of the list while they are scrolled wholly
        /// out of sight: "↓ 1 new" at the bottom for rows below, "↑ 1 new" at the top for rows
        /// above. A mark on a row says nothing about a row nobody has scrolled to. Null for none.
        /// </summary>
        public RowMark TagMark { get; set; }

        /// <summary>What the tag calls the rows it counts: "new" makes "↓ 1 new".</summary>
        public string TagWord { get; set; } = "new";

        /// <summary>The tag's fill, the mark's own colour.</summary>
        public Color TagColor { get; set; } = Color.SeaGreen;

        /// <summary>How many tagged rows lie wholly below the visible rows, or wholly above.</summary>
        public int TagCount(bool below)
        {
            ListViewItem nearest;
            return Tagged(below, out nearest);
        }

        /// <summary>Where the tag for that edge is drawn, in client coordinates; empty when there is none.</summary>
        public Rectangle TagBounds(bool below)
        {
            ListViewItem nearest;
            var count = Tagged(below, out nearest);
            return count == 0 ? Rectangle.Empty : TagRect(below, TagText(below, count));
        }

        /// <summary>
        /// What a click on a tag does: brings the nearest tagged row in that direction into view,
        /// without selecting, ticking or focusing anything. It lands mid-list rather than at the
        /// edge, where the eye has to hunt for it, and takes along as many other tagged rows as fit
        /// around it, so a handful of new rows close together are all seen at once. The next click
        /// walks on to whichever are still out of sight.
        /// </summary>
        public bool ShowNextTagged(bool below)
        {
            ListViewItem nearest;
            if (Tagged(below, out nearest) == 0)
            {
                return false;
            }

            var top = RowsTop();
            var bottom = ClientRectangle.Bottom;
            var span = TaggedRun(nearest.GetBounds(ItemBoundsPortion.Entire), bottom - top);

            // Report view scrolls by pixels, rounded to whole rows; the list clamps at either end.
            var dy = (span.Top + span.Bottom) / 2 - (top + bottom) / 2;
            SendMessage(Handle, LvmScroll, IntPtr.Zero, (IntPtr)dy);

            var now = nearest.GetBounds(ItemBoundsPortion.Entire);
            if (now.Top < top || now.Bottom > bottom)
            {
                nearest.EnsureVisible();
            }

            Invalidate();
            return true;
        }

        /// <summary>
        /// The run of tagged rows, by where they are drawn, that fits in a view <paramref name="height"/>
        /// tall together with <paramref name="target"/> and holds the most of them; the target alone
        /// when none fits beside it.
        /// </summary>
        private Rectangle TaggedRun(Rectangle target, int height)
        {
            var rows = new List<Rectangle>();
            foreach (ListViewItem item in Items)
            {
                if (TagMark.Applies(item))
                {
                    rows.Add(item.GetBounds(ItemBoundsPortion.Entire));
                }
            }

            rows.Sort((a, b) => a.Top.CompareTo(b.Top));
            var best = target;
            var most = 1;
            for (var first = 0; first < rows.Count && rows[first].Top <= target.Top; first++)
            {
                var count = 0;
                var end = rows[first].Bottom;
                for (var next = first; next < rows.Count && rows[next].Bottom - rows[first].Top <= height; next++)
                {
                    count++;
                    end = rows[next].Bottom;
                }

                if (end >= target.Bottom && count > most)
                {
                    most = count;
                    best = Rectangle.FromLTRB(target.Left, rows[first].Top, target.Right, end);
                }
            }

            return best;
        }

        /// <summary>
        /// Where the rows start: below the column header, which sits inside the client area.
        /// A row under the header is out of sight as surely as one past the bottom.
        /// </summary>
        private int RowsTop()
        {
            if (!IsHandleCreated || HeaderStyle == ColumnHeaderStyle.None)
            {
                return 0;
            }

            var header = SendMessage(Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
            NativeRect rect;
            if (header == IntPtr.Zero || !IsWindowVisible(header) || !GetWindowRect(header, out rect))
            {
                return 0;
            }

            return rect.Bottom - rect.Top;
        }

        /// <summary>
        /// The tagged rows wholly out of sight past one edge, and the nearest of them. Judged by
        /// where each row is drawn rather than by its index: the class list is grouped, and a
        /// group's rows are not drawn in the order they were added.
        /// </summary>
        private int Tagged(bool below, out ListViewItem nearest)
        {
            nearest = null;
            if (TagMark == null || TagMark.Applies == null || !IsHandleCreated || IsDisposed
                || View != View.Details || Items.Count == 0)
            {
                return 0;
            }

            var top = RowsTop();
            var bottom = ClientRectangle.Bottom;
            var count = 0;
            foreach (ListViewItem item in Items)
            {
                if (!TagMark.Applies(item))
                {
                    continue;
                }

                var bounds = item.GetBounds(ItemBoundsPortion.Entire);
                if (below ? bounds.Top >= bottom : bounds.Bottom <= top)
                {
                    count++;
                    if (nearest == null)
                    {
                        nearest = item;
                    }
                    else
                    {
                        var best = nearest.GetBounds(ItemBoundsPortion.Entire);
                        if (below ? bounds.Top < best.Top : bounds.Bottom > best.Bottom)
                        {
                            nearest = item;
                        }
                    }
                }
            }

            return count;
        }

        private string TagText(bool below, int count)
        {
            return (below ? "↓ " : "↑ ") + count + " " + TagWord;
        }

        /// <summary>
        /// A pill centred on the edge, in the list's own font, inside the client area - which
        /// already leaves out the scrollbar - and clear of the header at the top.
        /// </summary>
        private Rectangle TagRect(bool below, string text)
        {
            var size = TextRenderer.MeasureText(text, Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            var height = size.Height + 4;
            var width = size.Width + height;
            var client = ClientRectangle;
            var x = client.Left + Math.Max(0, (client.Width - width) / 2);
            var y = below ? client.Bottom - height - 4 : RowsTop() + 4;
            return new Rectangle(x, y, width, height);
        }

        private Rectangle TagAt(Point at, out bool below)
        {
            below = true;
            var rect = TagBounds(true);
            if (rect.Contains(at))
            {
                return rect;
            }

            below = false;
            rect = TagBounds(false);
            return rect.Contains(at) ? rect : Rectangle.Empty;
        }

        private void PaintTags()
        {
            using (var g = Graphics.FromHwnd(Handle))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                foreach (var below in new[] { true, false })
                {
                    ListViewItem nearest;
                    var count = Tagged(below, out nearest);
                    if (count == 0)
                    {
                        continue;
                    }

                    var text = TagText(below, count);
                    var rect = TagRect(below, text);
                    using (var path = Pill(rect))
                    using (var fill = new SolidBrush(TagColor))
                    {
                        g.FillPath(fill, path);
                    }

                    TextRenderer.DrawText(g, text, Font, rect, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                        | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                }
            }
        }

        private static GraphicsPath Pill(Rectangle rect)
        {
            var path = new GraphicsPath();
            var d = rect.Height;
            path.AddArc(rect.Left, rect.Top, d, d, 90, 180);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 180);
            path.CloseFigure();
            return path;
        }

        /// <summary>
        /// The tag is painted onto the client area at a fixed place, and a ListView scrolls by
        /// moving the pixels it has and repainting only the strip that comes into view - so a
        /// tag left to that would be dragged along with the rows and smear. Every way the rows
        /// move ends here, and repaints the list whole; the double buffer keeps that from
        /// flickering. Returns true when the message was the tag's and must not reach the list.
        /// </summary>
        private bool TagMessage(ref Message m)
        {
            if (TagMark == null)
            {
                return false;
            }

            switch (m.Msg)
            {
                case WmLButtonDown:
                case WmLButtonDblClk:
                {
                    var at = new Point((short)((long)m.LParam & 0xFFFF), (short)(((long)m.LParam >> 16) & 0xFFFF));
                    bool below;
                    if (TagAt(at, out below).IsEmpty)
                    {
                        return false;
                    }

                    // Swallowed, so the row underneath is neither selected nor focused.
                    ShowNextTagged(below);
                    m.Result = IntPtr.Zero;
                    return true;
                }

                case WmSetCursor:
                {
                    bool below;
                    if (TagAt(PointToClient(Cursor.Position), out below).IsEmpty)
                    {
                        return false;
                    }

                    Cursor.Current = Cursors.Hand;
                    m.Result = (IntPtr)1;
                    return true;
                }
            }

            return false;
        }

        private void AfterTagMessage(ref Message m)
        {
            if (TagMark == null)
            {
                return;
            }

            var moved = m.Msg == WmVScroll || m.Msg == WmMouseWheel || m.Msg == WmKeyDown || m.Msg == WmSize
                        || (m.Msg == WmReflectNotify && m.LParam != IntPtr.Zero
                            && Marshal.ReadInt32(m.LParam, IntPtr.Size * 2) == LvnEndScroll);
            if (moved)
            {
                Invalidate();
            }
        }
    }
}
