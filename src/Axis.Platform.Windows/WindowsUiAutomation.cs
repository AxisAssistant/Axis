using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using Axis.Core.Contracts.Platform;

namespace Axis.Platform.Windows;

/// <summary>On-demand, bounded Microsoft Active Accessibility snapshot of the foreground window.</summary>
public sealed class WindowsUiAutomation : IUiAutomation
{
    private readonly object sync = new();
    private readonly Dictionary<string, Element> elements = new();
    private long generation;
    private int activeActions;
    private int activeDiscoveries;
    private static readonly TimeSpan DiscoveryDeadline = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DiscoveryWorkBudget = TimeSpan.FromSeconds(2);
    internal const int MaxDiscoveryNodes = 256;
    internal const int MaxDiscoveryDepth = 8;
    private sealed record Element(IntPtr Window, uint ProcessId, object Accessible, int ChildId, string Name, string Role);
    public string CapabilityName => "ui_automation";
    public PlatformCapabilityAvailability GetAvailability() => OperatingSystem.IsWindows()
        ? PlatformCapabilityAvailability.Available()
        : PlatformCapabilityAvailability.Unavailable("UI automation requires Windows.");

    public Task<IReadOnlyList<UiElementInfo>> GetFocusedWindowElementsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        long snapshot;
        lock (sync)
        {
            if (activeDiscoveries >= 4)
                throw new InvalidOperationException("Accessibility discovery workers are busy.");
            elements.Clear();
            snapshot = ++generation;
            activeDiscoveries++;
        }
        long started = Stopwatch.GetTimestamp();
        var completion = new TaskCompletionSource<IReadOnlyList<UiElementInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { completion.TrySetResult(Enumerate(snapshot, started, cancellationToken)); }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { lock (sync) activeDiscoveries--; }
        }) { IsBackground = true, Name = "Axis MSAA discovery" };
        try { worker.SetApartmentState(ApartmentState.MTA); worker.Start(); }
        catch { lock (sync) activeDiscoveries--; throw; }
        return completion.Task.WaitAsync(DiscoveryDeadline, cancellationToken);
    }

    private IReadOnlyList<UiElementInfo> Enumerate(long snapshot, long started, CancellationToken cancellationToken)
    {
        var result = new List<UiElementInfo>();
        var discovered = new Dictionary<string, Element>();
        IntPtr window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out uint pid) == 0)
            return result;
        Guid iid = new("618736E0-3C3D-11CF-810C-00AA00389B71");
        if (AccessibleObjectFromWindow(window, 0xFFFFFFFC, ref iid, out object root) < 0 || root is null)
            return result;

        var pending = new Queue<(object Accessible, int Depth)>();
        var identities = new HashSet<IntPtr>();
        // Keep RCWs alive until discovery ends so their COM identities cannot be reused.
        var retained = new List<object>();
        bool Visit(object accessible, int depth)
        {
            IntPtr identity = Marshal.GetIUnknownForObject(accessible);
            try
            {
                if (!identities.Add(identity)) return false;
                retained.Add(accessible);
                if (depth < MaxDiscoveryDepth) pending.Enqueue((accessible, depth));
                return true;
            }
            finally { Marshal.Release(identity); }
        }

        Visit(root, 0);
        int inspected = 0;
        while (inspected < MaxDiscoveryNodes && Stopwatch.GetElapsedTime(started) < DiscoveryWorkBudget &&
            pending.TryDequeue(out var current))
        {
            CheckDiscoveryDeadline(started, cancellationToken);
            int count = Math.Max(0, ReadInt(current.Accessible, "accChildCount"));
            for (int offset = 0; offset < count && inspected < MaxDiscoveryNodes;)
            {
                if (Stopwatch.GetElapsedTime(started) >= DiscoveryWorkBudget) break;
                CheckDiscoveryDeadline(started, cancellationToken);
                int take = Math.Min(32, Math.Min(count - offset, MaxDiscoveryNodes - inspected));
                object[] children = new object[take];
                if (AccessibleChildren(current.Accessible, offset, take, children, out int obtained) < 0 || obtained <= 0)
                    break;
                offset += Math.Min(obtained, take);
                for (int i = 0; i < Math.Min(obtained, take); i++)
                {
                    if (Stopwatch.GetElapsedTime(started) >= DiscoveryWorkBudget) break;
                    CheckDiscoveryDeadline(started, cancellationToken);
                    inspected++;
                    object? child = children[i];
                    if (child is null) continue;
                    try
                    {
                        // Numeric child IDs may be reused. Resolve them to their own
                        // accessibility object before exposing or traversing them.
                        if (child is int childId)
                            child = current.Accessible.GetType().InvokeMember("accChild", BindingFlags.GetProperty,
                                null, current.Accessible, [childId]);
                        if (child is null || !Marshal.IsComObject(child)) continue;
                        object accessible = child;
                        string role = ReadString(accessible, "accRole", 0);
                        if (role == "9" && WindowFromAccessibleObject(accessible, out IntPtr childWindow) >= 0 &&
                            childWindow != IntPtr.Zero && IsChild(window, childWindow))
                        {
                            Guid clientId = new("618736E0-3C3D-11CF-810C-00AA00389B71");
                            if (AccessibleObjectFromWindow(childWindow, 0xFFFFFFFC, ref clientId, out object client) >= 0 && client is not null)
                                accessible = client;
                        }
                        int depth = current.Depth + 1;
                        if (!Visit(accessible, depth)) continue;
                        string name = ReadString(accessible, "accName", 0);
                        role = ReadString(accessible, "accRole", 0);
                        int state = int.TryParse(ReadString(accessible, "accState", 0), out int s) ? s : 1;
                        if (name.Length == 0) continue;
                        string id = Guid.NewGuid().ToString("N");
                        discovered[id] = new Element(window, pid, accessible, 0, name, role);
                        result.Add(new UiElementInfo(id, name, DisplayRole(role), (state & 1) == 0));
                    }
                    catch (Exception ex) when (ex is COMException or TargetInvocationException or MissingMethodException) { }
                }
            }
        }
        lock (sync)
        {
            CheckDiscoveryDeadline(started, cancellationToken);
            if (generation != snapshot || GetForegroundWindow() != window)
                result.Clear();
            else
                foreach (var entry in discovered) elements.Add(entry.Key, entry.Value);
        }
        GC.KeepAlive(retained);
        return result;
    }

    private static void CheckDiscoveryDeadline(long started, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Stopwatch.GetElapsedTime(started) >= DiscoveryDeadline)
            throw new TimeoutException("Accessibility discovery exceeded its deadline.");
    }

    public Task<bool> InvokeElementAsync(string elementId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(elementId);
        Element item;
        lock (sync)
        {
            if (!elements.TryGetValue(elementId, out var found) || activeActions >= 4)
                return Task.FromResult(false);
            // Numeric MSAA child IDs can be reused for a different control.
            // Only a separately returned accessibility object can be invoked.
            if (!CanInvokeChild(found.ChildId))
            {
                elements.Remove(elementId);
                return Task.FromResult(false);
            }
            item = found;
            elements.Remove(elementId);
            activeActions++;
        }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Some MSAA providers block until a modal dialog closes. Use a dedicated
        // STA so enumeration and actions on that dialog can continue.
        var worker = new Thread(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != item.Window ||
                    GetWindowThreadProcessId(item.Window, out uint pid) == 0 || pid != item.ProcessId)
                { completion.TrySetResult(false); return; }
                if (ReadString(item.Accessible, "accName", item.ChildId) != item.Name ||
                    ReadString(item.Accessible, "accRole", item.ChildId) != item.Role ||
                    !int.TryParse(ReadString(item.Accessible, "accState", item.ChildId), out int state) ||
                    (state & 1) != 0 || string.IsNullOrEmpty(ReadString(item.Accessible, "accDefaultAction", item.ChildId)))
                { completion.TrySetResult(false); return; }
                cancellationToken.ThrowIfCancellationRequested();
                if (GetForegroundWindow() != item.Window) { completion.TrySetResult(false); return; }
                item.Accessible.GetType().InvokeMember("accDoDefaultAction", BindingFlags.InvokeMethod,
                    null, item.Accessible, [item.ChildId]);
                completion.TrySetResult(true);
            }
            catch (Exception ex) when (ex is COMException or TargetInvocationException or MissingMethodException)
            { completion.TrySetResult(false); }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { lock (sync) activeActions--; }
        }) { IsBackground = true, Name = "Axis MSAA action" };
        try
        {
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        catch { lock (sync) activeActions--; throw; }
        // Cancellation stops waiting. A native action already dispatched may
        // still complete, and its worker retains its slot until it returns.
        return completion.Task.WaitAsync(cancellationToken);
    }

    internal static string DisplayRole(string role) => role switch
    {
        "9" => "Window", "10" => "Client", "12" => "MenuItem", "15" => "Document",
        "16" => "Pane", "18" => "Dialog", "21" => "Separator", "22" => "ToolBar",
        "23" => "StatusBar", "24" => "Table", "28" => "Row", "29" => "Cell",
        "30" => "Link", "33" => "List", "34" => "ListItem", "35" => "Tree",
        "36" => "TreeItem", "37" => "Tab", "40" => "Graphic", "41" => "StaticText",
        "42" => "Text", "43" => "Button", "44" => "CheckBox", "45" => "RadioButton",
        "46" => "ComboBox", "48" => "ProgressBar", "51" => "Slider", "52" => "SpinButton",
        "60" => "TabList", _ => int.TryParse(role, out _) ? "MSAA:" + role : role
    };

    internal static bool CanInvokeChild(int childId) => childId == 0;

    private static int ReadInt(object obj, string property)
    {
        try { return Convert.ToInt32(obj.GetType().InvokeMember(property, BindingFlags.GetProperty, null, obj, null)); }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or MissingMethodException) { return 0; }
    }

    private static string ReadString(object obj, string property, int childId)
    {
        object? value = obj.GetType().InvokeMember(property, BindingFlags.GetProperty, null, obj, [childId]);
        string text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        return text.Length > 1024 ? text[..1024] : text;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object accessible);
    private static int WindowFromAccessibleObject(object accessible, out IntPtr window)
    {
        using var pointer = new AccessiblePointer(accessible);
        return WindowFromAccessibleObjectNative(pointer.Value, out window);
    }
    private static int AccessibleChildren(object accessible, int start, int count, object[] children, out int obtained)
    {
        using var pointer = new AccessiblePointer(accessible);
        return AccessibleChildrenNative(pointer.Value, start, count, children, out obtained);
    }
    private sealed class AccessiblePointer : IDisposable
    {
        public IntPtr Value { get; }
        public AccessiblePointer(object accessible)
        {
            IntPtr unknown = Marshal.GetIUnknownForObject(accessible);
            try
            {
                Guid iid = new("618736E0-3C3D-11CF-810C-00AA00389B71");
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out IntPtr pointer));
                Value = pointer;
            }
            finally { Marshal.Release(unknown); }
        }
        public void Dispose() => Marshal.Release(Value);
    }
    [DllImport("oleacc.dll", EntryPoint = "WindowFromAccessibleObject")]
    private static extern int WindowFromAccessibleObjectNative(IntPtr accessible, out IntPtr window);
    [DllImport("oleacc.dll", EntryPoint = "AccessibleChildren")]
    private static extern int AccessibleChildrenNative(IntPtr accessible,
        int start, int count, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Struct, SizeParamIndex = 2)] object[] children,
        out int obtained);
}
