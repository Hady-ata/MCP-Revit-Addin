using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace MCP.Core.Server
{
    /// <summary>
    /// Looks at and operates Revit's own windows through Windows UI Automation: get_revit_ui and
    /// revit_ui_action. No Revit API is used and nothing here waits for Revit's main thread, so both
    /// tools answer while a dialog blocks Revit, which is when they are needed.
    /// Only windows of this Revit process are ever touched.
    /// </summary>
    public static class RevitUi
    {
        private const int FindSeconds = 10;
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, AutomationElement> Refs = new Dictionary<string, AutomationElement>();

        private static readonly HashSet<string> Interactive = new HashSet<string>
        {
            "Button", "CheckBox", "RadioButton", "Edit", "ComboBox", "ListItem", "TabItem", "MenuItem", "Hyperlink",
            "SplitButton", "TreeItem", "Slider", "Spinner"
        };

        // ───────────────────────────── get_revit_ui ─────────────────────────────

        public static object Look(JsonElement args)
        {
            var action = (Text(args, "action") ?? "windows").Trim().ToLowerInvariant();
            switch (action)
            {
                case "windows": return Windows();
                case "inspect": return Inspect(args);
                case "find": return Find(args);
                case "screenshot": return Screenshot(args);
                default: throw new ArgumentException("'action' must be 'windows', 'inspect', 'find' or 'screenshot'.");
            }
        }

        private static object Windows()
        {
            var main = MainWindow();
            var blocked = main != IntPtr.Zero && !IsWindowEnabled(main);
            var windows = TopLevelWindows().Select(h => Describe(h, main)).ToList();
            var others = windows.Count(w => !(bool)w["isMainWindow"]);

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["blocked"] = blocked,
                ["summary"] = $"{others} other window(s) open; Revit's main window is {(blocked ? "BLOCKED by a dialog" : "not blocked")}.",
                ["windows"] = windows
            };
        }

        private static Dictionary<string, object> Describe(IntPtr handle, IntPtr main)
        {
            GetWindowRect(handle, out var r);
            var className = ClassName(handle);
            var isMain = handle == main;
            var owned = GetWindow(handle, 4 /* GW_OWNER */) != IntPtr.Zero;
            return new Dictionary<string, object>
            {
                ["handle"] = handle.ToInt64(),
                ["title"] = Title(handle),
                ["class"] = className,
                ["isMainWindow"] = isMain,
                ["kind"] = isMain ? "main" : className == "#32770" || owned ? "dialog" : "window",
                ["enabled"] = IsWindowEnabled(handle),
                ["bounds"] = new[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top }
            };
        }

        private static object Inspect(JsonElement args)
        {
            var handle = Target(args);
            var includeAll = Flag(args, "includeAll", false);
            var max = Math.Max(1, Number(args, "max") ?? 150);
            var root = AutomationElement.FromHandle(handle);

            var text = new StringBuilder();
            var elements = new List<Dictionary<string, object>>();
            lock (Gate)
            {
                Refs.Clear();
                foreach (var element in Walk(root, TimeSpan.FromSeconds(FindSeconds)))
                {
                    var type = TypeName(element);
                    var name = Safe(() => element.Current.Name) ?? "";
                    if (type == "Text" && name.Length > 0) text.AppendLine(name);
                    if (!includeAll && !Interactive.Contains(type)) continue;
                    if (!includeAll && Safe(() => element.Current.IsOffscreen, true)) continue;

                    elements.Add(Row(element, Remember(element)));
                    if (elements.Count >= max) break;
                }
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["window"] = new Dictionary<string, object> { ["handle"] = handle.ToInt64(), ["title"] = Title(handle) },
                ["text"] = text.ToString().Trim(),
                ["count"] = elements.Count,
                ["elements"] = elements
            };
        }

        private static object Find(JsonElement args)
        {
            var name = Text(args, "name");
            var automationId = Text(args, "automationId");
            var controlType = Text(args, "controlType");
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
                throw new ArgumentException("'find' needs 'name' or 'automationId'.");
            var max = Math.Max(1, Number(args, "max") ?? 20);

            var roots = HasTarget(args) ? new List<IntPtr> { Target(args) } : TopLevelWindows();
            var found = new List<Dictionary<string, object>>();
            var clock = Stopwatch.StartNew();
            var timedOut = false;

            lock (Gate)
            {
                Refs.Clear();
                foreach (var handle in roots)
                {
                    var left = TimeSpan.FromSeconds(FindSeconds) - clock.Elapsed;
                    if (left <= TimeSpan.Zero) { timedOut = true; break; }

                    AutomationElement root;
                    try { root = AutomationElement.FromHandle(handle); }
                    catch (Exception ex) when (IsAutomationFailure(ex)) { continue; }

                    foreach (var element in Walk(root, left))
                    {
                        if (!Matches(element, name, automationId, controlType)) continue;
                        var row = Row(element, Remember(element));
                        row["window"] = Title(handle);
                        found.Add(row);
                        if (found.Count >= max) break;
                    }
                    if (found.Count >= max) break;
                }
                if (clock.Elapsed >= TimeSpan.FromSeconds(FindSeconds)) timedOut = true;
            }

            var result = new Dictionary<string, object> { ["status"] = "success", ["count"] = found.Count, ["elements"] = found };
            if (timedOut) result["note"] = $"The search stopped after {FindSeconds} s; there may be more. Narrow it with handle or windowTitle.";
            return result;
        }

        private static object Screenshot(JsonElement args)
        {
            var handle = HasTarget(args) ? Target(args) : Flag(args, "dialog", true) ? Topmost() : MainWindow();
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Revit's window was not found.");
            GetWindowRect(handle, out var r);
            int width = r.Right - r.Left, height = r.Bottom - r.Top;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("The window has no size on screen (it may be minimised).");

            var screen = GetDC(IntPtr.Zero);
            var memory = CreateCompatibleDC(screen);
            var bitmap = CreateCompatibleBitmap(screen, width, height);
            var previous = SelectObject(memory, bitmap);
            byte[] png;
            try
            {
                BitBlt(memory, 0, 0, width, height, screen, r.Left, r.Top, 0x00CC0020 /* SRCCOPY */);
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    png = stream.ToArray();
                }
            }
            finally
            {
                SelectObject(memory, previous);
                DeleteObject(bitmap);
                DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["window"] = new Dictionary<string, object> { ["handle"] = handle.ToInt64(), ["title"] = Title(handle) },
                ["note"] = "The image is what is on screen where the window is; a window in front of it is in the picture too.",
                ["files"] = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["bytes"] = png.Length, ["mimeType"] = "image/png", ["base64"] = Convert.ToBase64String(png) }
                }
            };
        }

        // ───────────────────────────── revit_ui_action ─────────────────────────────

        public static object Act(JsonElement args)
        {
            var action = (Text(args, "action") ?? "").Trim().ToLowerInvariant();
            switch (action)
            {
                case "click": return Click(args);
                case "set_text": return SetText(args);
                case "key": return Keys(args);
                default: throw new ArgumentException("'action' must be 'click', 'set_text' or 'key'.");
            }
        }

        private static object Click(JsonElement args)
        {
            var element = Resolve(args);
            var name = Safe(() => element.Current.Name) ?? "";
            string how;

            if (Flag(args, "mouse", false))
            {
                var rect = element.Current.BoundingRectangle;
                if (rect.IsEmpty) throw new InvalidOperationException("The control has no position on screen.");
                var x = (int)(rect.Left + rect.Width / 2);
                var y = (int)(rect.Top + rect.Height / 2);
                SetCursorPos(x, y);
                var times = Flag(args, "double", false) ? 2 : 1;
                for (var i = 0; i < times; i++)
                {
                    mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
                    Thread.Sleep(60);
                }
                how = times == 2 ? "mouse double-click" : "mouse click";
            }
            else
            {
                // A button that opens a dialog does not return until that dialog closes, so do not wait for it.
                how = null;
                var press = Task.Run(() =>
                {
                    if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) { how = "pressed"; ((InvokePattern)invoke).Invoke(); }
                    else if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) { how = "toggled"; ((TogglePattern)toggle).Toggle(); }
                    else if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) { how = "selected"; ((SelectionItemPattern)select).Select(); }
                    else if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand)) { how = "expanded"; ((ExpandCollapsePattern)expand).Expand(); }
                    else throw new InvalidOperationException("This control cannot be pressed by automation. Try again with mouse=true.");
                });
                try
                {
                    press.Wait(TimeSpan.FromSeconds(2));
                }
                catch (AggregateException ex)
                {
                    throw ex.InnerException ?? ex;
                }
                how = how ?? "pressed";
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success", ["action"] = "click", ["control"] = name, ["how"] = how,
                ["next"] = "Call get_revit_ui windows to see what happened."
            };
        }

        private static object SetText(JsonElement args)
        {
            var text = Text(args, "text") ?? throw new ArgumentException("'set_text' needs 'text'.");
            var element = Resolve(args);
            if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                throw new InvalidOperationException("This control does not take text.");
            var value = (ValuePattern)pattern;
            if (value.Current.IsReadOnly) throw new InvalidOperationException("This field is read-only.");
            value.SetValue(text);

            return new Dictionary<string, object>
            {
                ["status"] = "success", ["action"] = "set_text", ["control"] = Safe(() => element.Current.Name) ?? "", ["text"] = text
            };
        }

        private static object Keys(JsonElement args)
        {
            var keys = Text(args, "keys");
            if (string.IsNullOrWhiteSpace(keys)) throw new ArgumentException("'key' needs 'keys', e.g. 'Escape', 'Enter', 'Ctrl+Z' or 'WA'.");
            var repeat = Math.Max(1, Math.Min(Number(args, "repeat") ?? 1, 10));
            var strokes = ParseKeys(keys.Trim());

            var handle = HasTarget(args) ? Target(args) : Topmost();
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Revit's window was not found.");
            SetForegroundWindow(handle);
            Thread.Sleep(120);
            if (GetForegroundWindow() != handle && !OwnWindow(GetForegroundWindow()))
                throw new InvalidOperationException("Revit could not be brought to the front, so no keys were sent. Ask the user to click the Revit window.");

            for (var i = 0; i < repeat; i++)
            {
                foreach (var stroke in strokes)
                {
                    foreach (var modifier in stroke.Modifiers) keybd_event(modifier, 0, 0, UIntPtr.Zero);
                    keybd_event(stroke.Key, 0, 0, UIntPtr.Zero);
                    keybd_event(stroke.Key, 0, 2, UIntPtr.Zero);
                    foreach (var modifier in Enumerable.Reverse(stroke.Modifiers)) keybd_event(modifier, 0, 2, UIntPtr.Zero);
                    Thread.Sleep(40);
                }
                Thread.Sleep(80);
            }

            return new Dictionary<string, object>
            {
                ["status"] = "success", ["action"] = "key", ["keys"] = keys, ["repeat"] = repeat, ["window"] = Title(handle),
                ["next"] = "Call get_revit_ui windows to see what happened."
            };
        }

        private sealed class Stroke
        {
            public List<byte> Modifiers = new List<byte>();
            public byte Key;
        }

        private static readonly Dictionary<string, byte> NamedKeys = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
        {
            ["escape"] = 0x1B, ["esc"] = 0x1B, ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20,
            ["delete"] = 0x2E, ["del"] = 0x2E, ["backspace"] = 0x08, ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
            ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73, ["f5"] = 0x74, ["f6"] = 0x75,
            ["f7"] = 0x76, ["f8"] = 0x77, ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B
        };

        /// <summary>'Escape', 'Ctrl+Z', or a run of letters and digits typed one after the other ('WA').</summary>
        private static List<Stroke> ParseKeys(string keys)
        {
            var parts = keys.Split('+').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            var modifiers = new List<byte>();
            foreach (var part in parts.Take(parts.Count - 1))
            {
                switch (part.ToLowerInvariant())
                {
                    case "ctrl": case "control": modifiers.Add(0x11); break;
                    case "shift": modifiers.Add(0x10); break;
                    case "alt": modifiers.Add(0x12); break;
                    default: throw new ArgumentException($"Unknown modifier '{part}'. Use Ctrl, Shift or Alt.");
                }
            }

            var last = parts.Count == 0 ? "" : parts[parts.Count - 1];
            if (NamedKeys.TryGetValue(last, out var named)) return new List<Stroke> { new Stroke { Modifiers = modifiers, Key = named } };
            if (last.Length == 0 || !last.All(char.IsLetterOrDigit))
                throw new ArgumentException($"Unknown key '{keys}'. Use a key name (Escape, Enter, Tab, Delete, F1-F12, arrows), Ctrl+letter, or letters such as 'WA'.");
            if (modifiers.Count > 0 && last.Length > 1) throw new ArgumentException("With Ctrl, Shift or Alt give one key, e.g. 'Ctrl+Z'.");

            return last.ToUpperInvariant().Select(c => new Stroke { Modifiers = modifiers, Key = (byte)c }).ToList();
        }

        // ───────────────────────────── elements ─────────────────────────────

        private static AutomationElement Resolve(JsonElement args)
        {
            var reference = Text(args, "ref");
            if (!string.IsNullOrWhiteSpace(reference))
            {
                lock (Gate)
                    if (Refs.TryGetValue(reference.Trim(), out var known))
                    {
                        if (Safe(() => known.Current.ProcessId, -1) == -1)
                            throw new InvalidOperationException($"'{reference}' is no longer on screen. Call get_revit_ui inspect again.");
                        return known;
                    }
                throw new ArgumentException($"Unknown ref '{reference}'. Refs come from the latest get_revit_ui inspect or find.");
            }

            var name = Text(args, "name");
            var automationId = Text(args, "automationId");
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
                throw new ArgumentException("Give 'ref', 'name' or 'automationId' to say which control.");

            var root = AutomationElement.FromHandle(Target(args));
            AutomationElement partial = null;
            foreach (var element in Walk(root, TimeSpan.FromSeconds(FindSeconds)))
            {
                if (!string.IsNullOrWhiteSpace(automationId))
                {
                    if (Safe(() => element.Current.AutomationId) == automationId) return element;
                    continue;
                }
                if (!Interactive.Contains(TypeName(element))) continue;
                var label = Clean(Safe(() => element.Current.Name));
                if (string.Equals(label, Clean(name), StringComparison.OrdinalIgnoreCase)) return element;
                if (partial == null && label.IndexOf(Clean(name), StringComparison.OrdinalIgnoreCase) >= 0) partial = element;
            }
            return partial ?? throw new InvalidOperationException($"No control '{name ?? automationId}' in that window. Call get_revit_ui inspect to see what it has.");
        }

        /// <summary>Button text as read: without the '&amp;' that marks its keyboard letter.</summary>
        private static string Clean(string text) => (text ?? "").Replace("&", "").Trim();

        private static bool Matches(AutomationElement element, string name, string automationId, string controlType)
        {
            if (!string.IsNullOrWhiteSpace(controlType) && !string.Equals(TypeName(element), controlType.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(automationId) && Safe(() => element.Current.AutomationId) != automationId) return false;
            if (!string.IsNullOrWhiteSpace(name) &&
                Clean(Safe(() => element.Current.Name)).IndexOf(Clean(name), StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        private static string Remember(AutomationElement element)
        {
            var key = "e" + (Refs.Count + 1);
            Refs[key] = element;
            return key;
        }

        private static Dictionary<string, object> Row(AutomationElement element, string reference)
        {
            var row = new Dictionary<string, object>
            {
                ["ref"] = reference,
                ["type"] = TypeName(element),
                ["name"] = Safe(() => element.Current.Name) ?? "",
                ["enabled"] = Safe(() => element.Current.IsEnabled, false)
            };
            var id = Safe(() => element.Current.AutomationId);
            if (!string.IsNullOrEmpty(id)) row["automationId"] = id;

            try
            {
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
                    row["checked"] = ((TogglePattern)toggle).Current.ToggleState == ToggleState.On;
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                    row["value"] = ((ValuePattern)value).Current.Value;
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                    row["selected"] = ((SelectionItemPattern)selection).Current.IsSelected;
            }
            catch (Exception ex) when (IsAutomationFailure(ex))
            {
                // the control went away while it was read: its row stays without state
            }
            return row;
        }

        private static string TypeName(AutomationElement element)
        {
            var name = Safe(() => element.Current.ControlType.ProgrammaticName) ?? "";
            return name.StartsWith("ControlType.", StringComparison.Ordinal) ? name.Substring(12) : name;
        }

        /// <summary>Every element under a root, breadth first, until the time is up.</summary>
        private static IEnumerable<AutomationElement> Walk(AutomationElement root, TimeSpan budget)
        {
            var clock = Stopwatch.StartNew();
            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<AutomationElement>();
            queue.Enqueue(root);

            while (queue.Count > 0 && clock.Elapsed < budget)
            {
                var parent = queue.Dequeue();
                AutomationElement child;
                try { child = walker.GetFirstChild(parent); }
                catch (Exception ex) when (IsAutomationFailure(ex)) { continue; }

                while (child != null && clock.Elapsed < budget)
                {
                    yield return child;
                    queue.Enqueue(child);
                    try { child = walker.GetNextSibling(child); }
                    catch (Exception ex) when (IsAutomationFailure(ex)) { child = null; }
                }
            }
        }

        private static bool IsAutomationFailure(Exception ex) =>
            ex is ElementNotAvailableException || ex is InvalidOperationException || ex is COMException || ex is TimeoutException || ex is ArgumentException;

        private static T Safe<T>(Func<T> read, T fallback = default(T))
        {
            try { return read(); }
            catch (Exception ex) when (IsAutomationFailure(ex)) { return fallback; }
        }

        // ───────────────────────────── windows ─────────────────────────────

        private static IntPtr MainWindow()
        {
            var known = SessionState.MainWindow;
            return known != IntPtr.Zero ? known : Process.GetCurrentProcess().MainWindowHandle;
        }

        /// <summary>The window that has the user's attention in Revit: the dialog on top, else the main window.</summary>
        private static IntPtr Topmost()
        {
            var main = MainWindow();
            if (main == IntPtr.Zero) return IntPtr.Zero;
            var popup = GetLastActivePopup(main);
            if (popup != IntPtr.Zero && popup != main && IsWindowVisible(popup)) return popup;
            if (!IsWindowEnabled(main))
            {
                var dialog = TopLevelWindows().FirstOrDefault(h => h != main && IsWindowEnabled(h) && GetWindow(h, 4) != IntPtr.Zero);
                if (dialog != IntPtr.Zero) return dialog;
            }
            return main;
        }

        private static bool HasTarget(JsonElement args) => Number(args, "handle") != null || !string.IsNullOrWhiteSpace(Text(args, "windowTitle"));

        private static IntPtr Target(JsonElement args)
        {
            var handle = LongNumber(args, "handle");
            if (handle != null)
            {
                var pointer = new IntPtr(handle.Value);
                if (!OwnWindow(pointer)) throw new ArgumentException($"{handle} is not a window of this Revit session. Take handles from get_revit_ui windows.");
                return pointer;
            }

            var title = Text(args, "windowTitle");
            if (!string.IsNullOrWhiteSpace(title))
            {
                var match = TopLevelWindows().FirstOrDefault(h => Title(h).IndexOf(title.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
                if (match == IntPtr.Zero) throw new ArgumentException($"Revit has no window whose title contains '{title}'.");
                return match;
            }

            var top = Topmost();
            if (top == IntPtr.Zero) throw new InvalidOperationException("Revit's window was not found.");
            return top;
        }

        private static bool OwnWindow(IntPtr handle)
        {
            if (handle == IntPtr.Zero || !IsWindow(handle)) return false;
            GetWindowThreadProcessId(handle, out var pid);
            return pid == (uint)Process.GetCurrentProcess().Id;
        }

        private static List<IntPtr> TopLevelWindows()
        {
            var own = (uint)Process.GetCurrentProcess().Id;
            var result = new List<IntPtr>();
            EnumWindows((handle, _) =>
            {
                GetWindowThreadProcessId(handle, out var pid);
                if (pid == own && IsWindowVisible(handle) && GetWindowRect(handle, out var r) && r.Right > r.Left && r.Bottom > r.Top)
                    result.Add(handle);
                return true;
            }, IntPtr.Zero);

            var main = MainWindow();
            return result.OrderBy(h => h == main ? 0 : 1).ToList();
        }

        private static string Title(IntPtr handle)
        {
            var text = new StringBuilder(512);
            GetWindowText(handle, text, text.Capacity);
            return text.ToString();
        }

        private static string ClassName(IntPtr handle)
        {
            var text = new StringBuilder(256);
            GetClassName(handle, text, text.Capacity);
            return text.ToString();
        }

        // ───────────────────────────── arguments ─────────────────────────────

        private static string Text(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static long? LongNumber(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : (long?)null;

        private static int? Number(JsonElement args, string name)
        {
            var value = LongNumber(args, name);
            return value == null ? (int?)null : (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, value.Value));
        }

        private static bool Flag(JsonElement args, string name, bool fallback)
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return fallback;
            return v.ValueKind == JsonValueKind.True || (v.ValueKind != JsonValueKind.False && fallback);
        }

        // ───────────────────────────── Win32 ─────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowEnabled(IntPtr handle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr handle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr handle, out Rect rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder text, int count);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
        [DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr handle);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
        [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr handle);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr handle, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr item);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);
    }
}
