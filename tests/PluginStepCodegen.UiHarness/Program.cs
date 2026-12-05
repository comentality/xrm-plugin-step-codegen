using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using PluginStepCodegen.Harness;
using PluginStepCodegen.Logic;

namespace PluginStepCodegen.UiHarness
{
    /// <summary>
    /// Hosts the tool's control in a bare form, fills it with sample rows and screenshots it, so
    /// layout work can be checked without XrmToolBox and without a Dataverse connection. Run it
    /// through ui.ps1 rather than directly.
    ///
    ///   uiharness.exe &lt;width&gt; &lt;height&gt; &lt;output.png&gt; [comment] [source folder] [window title]
    ///
    /// The three optional arguments exist for the screenshots in the README, which want the other
    /// output mode, a folder path that is somebody's project rather than this machine's, and a
    /// title that names the tool. Everything they change is a value the control would have been
    /// given anyway; nothing about the render is faked for the camera.
    ///
    /// The control is driven the way XrmToolBox drives it - construct, dock, show - so anything
    /// the real tool does on Load and Resize happens here too. Sample data goes in through
    /// reflection: the lists and their backing fields are private, and exposing them for a test
    /// harness would be a worse trade than this file knowing their names.
    ///
    /// This one photographs the layout. Its sibling, the slow harness, drives the same control
    /// against an environment that answers slowly; the sample data and the capture are shared.
    /// </summary>
    internal static class Program
    {
        private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine(
                    "usage: uiharness.exe <width> <height> <output.png> [comment] [source folder] [window title]");
                return 2;
            }

            var width = int.Parse(args[0]);
            var height = int.Parse(args[1]);
            var outPath = args[2];
            var comment = args.Length > 3 && args[3].Equals("comment", StringComparison.OrdinalIgnoreCase);
            // The source column scans whatever this points at, so the default is a seeded sample
            // tree beside the shots rather than this machine's own files.
            var folder = args.Length > 4
                ? args[4]
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2])), "sample-src");
            var title = args.Length > 5 ? args[5] : "Plugin Step Codegen UI harness";

            // Without this a layout mistake surfaces as a modal error dialog on a machine nobody
            // is looking at, and the run just hangs until it is killed.
            var failures = new List<string>();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => failures.Add(e.Exception.ToString());

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var control = new PluginStepCodegenControl { Dock = DockStyle.Fill };
            var form = new QuietForm
            {
                Text = title,
                ClientSize = new Size(width, height)
            };
            form.Controls.Add(control);

            form.Shown += (s, e) =>
            {
                try { Populate(control, comment, folder); }
                catch (Exception ex) { failures.Add(ex.ToString()); }

                // Let the form settle before grabbing it: the lists redistribute their columns on
                // resize, the preview is debounced and then coloured in a pass of its own, and the
                // source scan runs on a worker and lands whenever it lands.
                var settle = new Timer { Interval = 1800 };
                settle.Tick += (s2, e2) =>
                {
                    settle.Stop();
                    if (Environment.GetEnvironmentVariable("UIHARNESS_DRAG") == "1")
                    {
                        try { File.WriteAllText(outPath + ".drag.txt", Drags(control)); }
                        catch (Exception ex) { failures.Add(ex.ToString()); }
                    }

                    try { Capture.Of(form, outPath); }
                    catch (Exception ex) { failures.Add(ex.ToString()); }

                    if (Environment.GetEnvironmentVariable("UIHARNESS_CUE") == "1")
                    {
                        try { Cue(control, form, outPath, failures); }
                        catch (Exception ex) { failures.Add(ex.ToString()); }
                    }

                    // Its own window, so its own shot. The box is opened without a modal loop,
                    // which is what the internal constructor is for; the button is pressed for
                    // real in the shipped tool, and here the claim being checked is what opens.
                    if (Environment.GetEnvironmentVariable("UIHARNESS_ABOUT") == "1")
                    {
                        try
                        {
                            var about = Comentality.Xtb.About.ToolAbout.FromPlugin(typeof(PluginStepCodegenPlugin),
                                "plugin-step-codegen", "https://github.com/comentality/xrm-plugin-step-codegen");
                            using (var box = new Comentality.Xtb.About.AboutBox(about))
                            {
                                box.StartPosition = FormStartPosition.Manual;
                                box.Location = form.Location;
                                box.Show();
                                Settle();
                                Capture.Of(box, outPath + ".about.png");
                                File.WriteAllText(outPath + ".about.txt", about.Version + "\r\n" + about.PageUrl
                                    + "\r\n" + about.ReleaseNotesUrl + "\r\n" + about.Diagnostics() + "\r\n" + about.MailTo());
                            }
                        }
                        catch (Exception ex) { failures.Add(ex.ToString()); }
                    }

                    form.Close();
                };
                settle.Start();
            };

            Application.Run(form);

            if (failures.Count == 0) return 0;

            var log = outPath + ".error.txt";
            File.WriteAllText(log, string.Join("\n----\n", failures));
            Console.Error.WriteLine("failed, see " + log);
            return 1;
        }

        private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
        private const int LVM_GETHEADER = 0x101F;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam);

        private static IntPtr Point(int x, int y)
        {
            return (IntPtr)((y << 16) | (x & 0xFFFF));
        }

        /// <summary>
        /// A press, a walk and a release, as mouse messages to the window under the pointer. A
        /// drag is the one thing no property set can stand in for: SplitterMoving only fires for
        /// a hand on the splitter, and the header only tracks a divider it saw pressed.
        /// </summary>
        private static void Drag(IntPtr hwnd, int x, int y, int dx, Action during)
        {
            SendMessage(hwnd, WM_LBUTTONDOWN, (IntPtr)1, Point(x, y));
            for (var step = 1; step <= 10; step++)
            {
                SendMessage(hwnd, WM_MOUSEMOVE, (IntPtr)1, Point(x + dx * step / 10, y));
                Application.DoEvents();
            }

            if (during != null) during();
            SendMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, Point(x + dx, y));
            Application.DoEvents();
        }

        private static void Settle()
        {
            for (var i = 0; i < 20; i++)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(10);
            }
        }

        /// <summary>
        /// Drags both splitters and a column divider by hand and says where each ended up, so the
        /// caps can be read as numbers: past the widest line, short of it, and back out again.
        /// </summary>
        private static string Drags(PluginStepCodegenControl control)
        {
            var log = new System.Text.StringBuilder();
            var main = Field<SplitContainer>(control, "_mainSplit");
            var right = Field<SplitContainer>(control, "_rightSplit");
            var types = Field<ListView>(control, "_lvTypes");

            Action<string, SplitContainer, string, int> split = (name, s, natural, dx) =>
            {
                var before = s.SplitterDistance;
                var x = s.SplitterRectangle.X + s.SplitterRectangle.Width / 2;
                var y = s.Height / 2;
                var mid = -1;
                Drag(s.Handle, x, y, dx, () => mid = s.SplitterDistance);
                var released = s.SplitterDistance;
                Settle();
                log.AppendLine(name + " drag " + dx + ": before " + before + ", mid-drag " + mid + ", on release "
                    + released + ", settled " + s.SplitterDistance + ", natural " + Field<int>(control, natural));
            };

            split("left", main, "_leftNatural", 200);
            split("left", main, "_leftNatural", -40);
            Invoke(control, "RenderAssemblies");
            Settle();
            log.AppendLine("left after a re-render: " + main.SplitterDistance);
            split("left", main, "_leftNatural", 200);

            split("source", right, "_sourceNatural", 200);
            split("source", right, "_sourceNatural", -40);
            Invoke(control, "RenderAssemblies");
            Settle();
            log.AppendLine("source after a re-render: " + right.SplitterDistance);
            split("source", right, "_sourceNatural", 200);

            var naturals = Field<Dictionary<ListView, int[]>>(control, "_columnNaturals")[types];
            var header = SendMessage(types.Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
            var divider = types.Columns[0].Width + types.Columns[1].Width;
            var was = types.Columns[1].Width;
            var midWidth = -1;
            Drag(header, divider, 8, 60, () => midWidth = types.Columns[1].Width);
            Settle();
            log.AppendLine("Steps divider drag 60: before " + was + ", mid-drag " + midWidth + ", settled "
                + types.Columns[1].Width + ", natural " + naturals[1]);
            return log.ToString();
        }

        private const int WM_MOUSEWHEEL = 0x020A;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetUpdateRect(IntPtr hwnd, out RECT rect, bool erase);

        /// <summary>
        /// The new-row cue, checked rather than only photographed: the tag shows for a new row
        /// below the fold, a click on it brings the row into view without selecting or focusing
        /// anything, the tag goes once the row is in view, a wheel scroll leaves no smear of it
        /// behind, the status line leads with the count, and the Managed switch counts the new
        /// row it hides. Writes the tag cropped to <c>.cue.png</c> for the changelog.
        /// </summary>
        private static void Cue(PluginStepCodegenControl control, Form form, string outPath, List<string> failures)
        {
            var log = new System.Text.StringBuilder();
            var list = (MarkedListView)Field<ListView>(control, "_lvAssemblies");
            var status = Field<Label>(control, "_lblStatus").Text;
            var managed = Field<CheckBox>(control, "_chkShowManaged").Text;
            var row = list.Items.Cast<ListViewItem>().Last();
            Action<bool, string> check = (ok, what) =>
            {
                log.AppendLine((ok ? "ok      " : "FAILED  ") + what);
                if (!ok) failures.Add(what);
            };

            check(status.StartsWith("1 new"), "the status line leads with the new count: \"" + status + "\"");

            // The count is drawn in the new mark's green and the rest of the line is not. Judged
            // on the shot, so it is what the paint really did rather than what was asked of it.
            var label = (StatusLabel)Field<Label>(control, "_lblStatus");
            int split;
            using (var g = label.CreateGraphics()) split = label.LeadRight(g);
            var statusShot = outPath + ".status.whole.png";
            Capture.Of(form, statusShot);
            using (var loaded = new Bitmap(statusShot))
            {
                var at = InShot(form, label);
                Func<int, int, int> greens = (from, to) =>
                {
                    var n = 0;
                    for (var x = at.X + from; x < at.X + to; x++)
                        for (var y = at.Y; y < at.Y + at.Height; y++)
                        {
                            var c = loaded.GetPixel(x, y);
                            if (c.R < 110 && c.G > c.R + 40 && c.G > c.B + 30) n++; // ink, not a ClearType fringe
                        }
                    return n;
                };
                var inLead = split > 0 ? greens(0, split) : 0;
                var inRest = greens(Math.Max(split, 0), at.Width);
                check(split > 0 && inLead > 10 && inRest == 0,
                    "\"1 new\" is drawn green and the rest of the line is not: " + inLead + " green pixels in the count, "
                    + inRest + " after it");
                var width = Math.Min(at.Width, split + 200);
                using (var cut = loaded.Clone(new Rectangle(at.X, at.Y, Math.Max(width, 1), at.Height), loaded.PixelFormat))
                    cut.Save(outPath + ".status.png");
            }
            File.Delete(statusShot);
            check(managed == "Managed (1)", "the Managed switch counts its rows and nothing else, new or not: \"" + managed + "\"");
            check(list.TagCount(true) == 1 && list.TagCount(false) == 0,
                "one new row below the fold, none above: " + list.TagCount(true) + " below, " + list.TagCount(false) + " above");

            var tag = list.TagBounds(true);
            if (!tag.IsEmpty)
            {
                // The bottom of the list with the tag on it: the last rows in view and the tag over them.
                using (var whole = new Bitmap(form.Width, form.Height))
                {
                    var shot = outPath + ".whole.png";
                    Capture.Of(form, shot);
                    using (var loaded = new Bitmap(shot)) using (var g = Graphics.FromImage(whole)) g.DrawImage(loaded, 0, 0);
                    File.Delete(shot);
                    var inShot = InShot(form, list);
                    var crop = new Rectangle(inShot.X, inShot.Y + tag.Bottom - 64, list.ClientSize.Width, 64 + 6);
                    crop.Intersect(new Rectangle(System.Drawing.Point.Empty, whole.Size));
                    using (var cut = whole.Clone(crop, whole.PixelFormat)) cut.Save(outPath + ".cue.png");
                }
            }

            var selectedBefore = list.SelectedItems.Count;
            var centre = new Point(tag.Left + tag.Width / 2, tag.Top + tag.Height / 2);
            SendMessage(list.Handle, WM_LBUTTONDOWN, (IntPtr)1, Point(centre.X, centre.Y));
            SendMessage(list.Handle, WM_LBUTTONUP, IntPtr.Zero, Point(centre.X, centre.Y));
            Settle();
            var bounds = row.GetBounds(ItemBoundsPortion.Entire);
            check(bounds.Top >= 0 && bounds.Bottom <= list.ClientSize.Height,
                "a click on the tag brings the new row into view: row at " + bounds.Top + ".." + bounds.Bottom
                + " in a list " + list.ClientSize.Height + " high");
            check(list.SelectedItems.Count == selectedBefore && !row.Selected && !row.Checked,
                "the click selects and ticks nothing");
            check(!list.Focused, "the click does not take the focus");
            check(list.TagCount(true) == 0, "the tag goes once the row is in view: " + list.TagCount(true) + " still below");

            // Back up a notch at a time, so the row drops below the fold and the tag comes back
            // while the rows are moving under it - which is where a smear would be left.
            for (var i = 0; i < 6; i++)
            {
                SendMessage(list.Handle, WM_MOUSEWHEEL, (IntPtr)(120 << 16), Point(0, 0));
                Settle();
            }

            check(list.TagCount(true) == 1, "scrolled back up, the tag is back: " + list.TagCount(true));

            // A smear cannot be photographed here: the shot is PrintWindow, which has the window
            // paint itself afresh, so the list always comes out clean. What can be checked is the
            // cause. The list scrolls by moving its pixels, tag and all, and marks only the strip
            // that came into view for repainting; straight after one notch down, before anything
            // has painted, the region waiting to be repainted has to be the whole list, or the tag
            // moved up with the rows stays there beside the one drawn afresh at the bottom.
            list.Update();
            SendMessage(list.Handle, WM_MOUSEWHEEL, (IntPtr)(-120 << 16), Point(0, 0));
            RECT pending;
            GetUpdateRect(list.Handle, out pending, false);
            var waiting = Rectangle.FromLTRB(pending.Left, pending.Top, pending.Right, pending.Bottom);
            check(waiting.Contains(new Rectangle(0, 0, list.ClientSize.Width, list.ClientSize.Height)),
                "a wheel notch with the tag up leaves the whole list to repaint, so the tag cannot smear: "
                + "waiting to repaint " + waiting + " of " + list.ClientSize);
            Settle();

            // Several new rows below the fold, the view back at the top. A click takes in every
            // one of them that fits together, and puts them around the middle of the view rather
            // than against its bottom edge.
            var fresh = Field<HashSet<Guid>>(control, "_newAssemblies");
            var rowsTop = (int)typeof(MarkedListView).GetMethod("RowsTop", Priv).Invoke(list, null);
            var rowHeight = row.GetBounds(ItemBoundsPortion.Entire).Height;
            var inView = (list.ClientSize.Height - rowsTop) / rowHeight;
            if (inView + 2 >= row.Index)
            {
                check(false, "the window is too tall for the mid-list checks: " + inView + " rows in view of " + list.Items.Count);
                File.WriteAllText(outPath + ".cue.txt", log.ToString());
                return;
            }

            var a = list.Items[inView];
            var b = list.Items[inView + 2];
            Func<ListViewItem, Rectangle> boundsOf = item => item.GetBounds(ItemBoundsPortion.Entire);
            Func<ListViewItem, bool> shown = item => boundsOf(item).Top >= rowsTop && boundsOf(item).Bottom <= list.ClientSize.Height;
            Action<string> clickBelow = what =>
            {
                list.EnsureVisible(0);
                list.Invalidate();
                Settle();
                var tagBelow = list.TagBounds(true);
                check(!tagBelow.IsEmpty, what + ": the tag is at the bottom");
                var c = new Point(tagBelow.Left + tagBelow.Width / 2, tagBelow.Top + tagBelow.Height / 2);
                SendMessage(list.Handle, WM_LBUTTONDOWN, (IntPtr)1, Point(c.X, c.Y));
                SendMessage(list.Handle, WM_LBUTTONUP, IntPtr.Zero, Point(c.X, c.Y));
                Settle();
            };

            fresh.Add(((AssemblyInfo)a.Tag).Id);
            fresh.Add(((AssemblyInfo)b.Tag).Id);
            if (row.Index - a.Index < inView)
            {
                clickBelow("three new rows below the fold");
                check(shown(a) && shown(b) && shown(row),
                    "one click shows all three new rows that fit together: rows at " + boundsOf(a).Top + ", " + boundsOf(b).Top
                    + ", " + boundsOf(row).Top + " in " + rowsTop + ".." + list.ClientSize.Height);
            }

            // The last row no longer new, so the two left can be centred without the list's end in the way.
            fresh.Remove(((AssemblyInfo)row.Tag).Id);
            clickBelow("two new rows mid-list");
            check(shown(a) && shown(b), "one click shows both: " + boundsOf(a).Top + ".." + boundsOf(b).Bottom);
            var off = (boundsOf(a).Top + boundsOf(b).Bottom) / 2 - (rowsTop + list.ClientSize.Height) / 2;
            check(Math.Abs(off) <= rowHeight,
                "around the middle of the list, not at an edge: " + off + " px from centre, a row is " + rowHeight);

            File.WriteAllText(outPath + ".cue.txt", log.ToString());
        }

        /// <summary>Where a control's client area falls in a shot of the whole window, frame included.</summary>
        private static Rectangle InShot(Form form, Control control)
        {
            var at = control.PointToScreen(System.Drawing.Point.Empty);
            return new Rectangle(at.X - form.Left, at.Y - form.Top, control.ClientSize.Width, control.ClientSize.Height);
        }

        private static T Field<T>(object target, string name)
        {
            var field = target.GetType().GetField(name, Priv);
            if (field == null) throw new MissingFieldException(target.GetType().Name, name);
            return (T)field.GetValue(target);
        }

        private static void Invoke(object target, string name)
        {
            var method = target.GetType().GetMethod(name, Priv);
            if (method == null) throw new MissingMethodException(target.GetType().Name, name);
            method.Invoke(target, null);
        }

        /// <summary>
        /// Fills the control's own state rather than its lists, then asks it to render: everything
        /// the screenshot is meant to show - the Microsoft count on the switch, the status line,
        /// the grouping, the preview - is computed on the way from one to the other.
        /// </summary>
        private static void Populate(PluginStepCodegenControl control, bool comment, string folder)
        {
            var assemblies = Sample.Assemblies();
            control.GetType().GetField("_assemblies", Priv).SetValue(control, assemblies);

            var typesByAssembly = Field<Dictionary<Guid, List<PluginTypeInfo>>>(control, "_typesByAssembly");
            var checkedAssemblies = Field<HashSet<Guid>>(control, "_checkedAssemblies");

            // The three that are ticked: one that carries most of the registrations, one small one,
            // and one that turned out to have nothing registered at all - which the list cannot show
            // and the status line has to.
            // Split the way RegistrationQuery splits it. A type with no steps is never listed -
            // there is nothing to write for it - and its name is kept only so the folder's copy of
            // it is not reported as unregistered. Handing the control the unsplit sample would
            // photograph a row the real tool cannot produce.
            var steplessNames = Field<HashSet<string>>(control, "_steplessClassNames");
            foreach (var assembly in assemblies.GetRange(0, 3))
            {
                checkedAssemblies.Add(assembly.Id);
                var types = Sample.Types(assembly);
                typesByAssembly[assembly.Id] = types.Where(t => t.Steps.Count > 0).ToList();
                foreach (var stepless in types.Where(t => t.Steps.Count == 0))
                {
                    steplessNames.Add(stepless.ClassName);
                }
            }

            // A folder that exists and holds one of everything the scan can find - a current file,
            // a stale one, plain ones, a duplicate pair, an unregistered class - so the source
            // column and every mark it feeds render in one shot. Seeded only when the folder is
            // empty or absent; a folder that already has files in it is left alone.
            Sample.SeedSourceFolder(folder, typesByAssembly);
            Field<TextBox>(control, "_txtFolder").Text = folder;

            // The state being faked is "assemblies loaded", which is what enables Refresh. Set on
            // the flag the control reads rather than on the button, because the button is worked
            // out from that flag every time anything else changes.
            control.GetType().GetField("_loaded", Priv).SetValue(control, true);

            if (comment)
            {
                Field<RadioButton>(control, "_rbComment").Checked = true;
            }

            // The unread marks, for the one shot that is about them: an assembly and a class the
            // control would have judged new against the environment's memory. The judgement is
            // skipped, not faked - the harness has no connection, so it has no memory to judge
            // against - and the sets it would have filled are filled by hand.
            // The new-row cue: Microsoft's rows shown, so the list is longer than its pane, and the
            // last of them new - below the fold. The ISV's assembly is new too, behind the Managed
            // switch, which is the one place a hidden new row is counted.
            if (Environment.GetEnvironmentVariable("UIHARNESS_CUE") == "1")
            {
                Field<CheckBox>(control, "_chkShowMicrosoft").Checked = true;
                var fresh = Field<HashSet<Guid>>(control, "_newAssemblies");
                fresh.Add(assemblies.Last(a => a.IsMicrosoft).Id);
                fresh.Add(assemblies.First(a => a.IsManaged && !a.IsMicrosoft).Id);
            }

            if (Environment.GetEnvironmentVariable("UIHARNESS_NEW") == "1")
            {
                Field<HashSet<Guid>>(control, "_newAssemblies").Add(assemblies[1].Id);
                var fresh = typesByAssembly[assemblies[0].Id];
                Field<HashSet<Guid>>(control, "_newTypes").Add(fresh[fresh.Count - 1].Id);
            }

            // A class with a step somebody is profiling, for the shot about the bug mark. Set on
            // the step exactly as RegistrationQuery sets it once it has read through the
            // profiler's stand-in; everything else about the step already reads as registered.
            // UIHARNESS_PROFILED=both puts it on the class that is also new, so the two marks
            // are seen sharing a row.
            var profiled = Environment.GetEnvironmentVariable("UIHARNESS_PROFILED");
            if (!string.IsNullOrEmpty(profiled))
            {
                var classes = typesByAssembly[assemblies[0].Id];
                var target = profiled == "both" ? classes[classes.Count - 1] : classes[1];
                target.Steps[0].IsProfiled = true;
            }

            Invoke(control, "RenderAssemblies");
            Invoke(control, "RenderTypes");

            // An env var rather than yet another positional argument: only one shot ever wants
            // the output pane collapsed, and the click is the honest way to get there. Deferred
            // until the background scan has rendered, which is the order a person does it in:
            // load, look, collapse.
            if (Environment.GetEnvironmentVariable("UIHARNESS_COLLAPSE_PREVIEW") == "1")
            {
                var collapse = new Timer { Interval = 1200 };
                collapse.Tick += (s, e) =>
                {
                    collapse.Stop();
                    Field<Button>(control, "_btnPreviewToggle").PerformClick();
                    // And a rescan at the collapsed width, so the shot proves the list can be
                    // rebuilt while it is wide - the case a resize glitch would eat rows in.
                    Invoke(control, "StartScan");
                };
                collapse.Start();
            }

            // A source row picked the way a person picks it, once the scan has filled the list
            // and the debounced preview has rendered, so the shot shows the preview following
            // the pick. The row is the third ticked class the scan found, so following it means
            // scrolling rather than already being at the top.
            if (Environment.GetEnvironmentVariable("UIHARNESS_SELECT_SOURCE") == "1")
            {
                var select = new Timer { Interval = 1200 };
                select.Tick += (s, e) =>
                {
                    select.Stop();
                    var blocks = Field<Dictionary<Guid, KeyValuePair<int, int>>>(control, "_previewBlocks");
                    var row = Field<ListView>(control, "_lvSource").Items.Cast<ListViewItem>()
                        .Where(i => i.Tag is Guid && blocks.ContainsKey((Guid)i.Tag))
                        .Skip(2).FirstOrDefault();
                    if (row == null) throw new InvalidOperationException("no source row for a ticked class");
                    row.Selected = true;
                };
                select.Start();
            }
        }
    }
}
