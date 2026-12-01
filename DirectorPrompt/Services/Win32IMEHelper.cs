using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DirectorPrompt.Services;

public static partial class Win32IMEHelper
{
    private const uint WM_IME_STARTCOMPOSITION = 0x010D;
    private const uint WM_IME_ENDCOMPOSITION   = 0x010E;
    private const uint WM_IME_COMPOSITION      = 0x010F;

    private const int GCS_COMPSTR   = 0x0008;
    private const int GCS_CURSORPOS = 0x0080;
    private const int GCS_RESULTSTR = 0x0800;

    private const uint CFS_EXCLUDE  = 0x0080;
    private const uint IACE_DEFAULT = 0x0010;

    private static readonly Dictionary<Window, WindowIMEAttachment> AttachedWindows = [];
    private static          bool                                    IsInitialized;

    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows() || IsInitialized)
            return;

        IsInitialized = true;
        Control.LoadedEvent.AddClassHandler<Window>
        (static (window, _) =>
            {
                if (!AttachedWindows.TryGetValue(window, out var attachment))
                {
                    attachment              =  new WindowIMEAttachment(window);
                    AttachedWindows[window] =  attachment;
                    window.Closed           += attachment.Detach;
                }

                attachment.Attach();
            }
        );
    }

    private static void Unregister(Window window) =>
        AttachedWindows.Remove(window);

    private static string? ReadCompositionString(nint himc, int index)
    {
        var byteLength = ImmGetCompositionString(himc, index, nint.Zero, 0);

        if (byteLength <= 0)
            return null;

        var buffer = Marshal.AllocHGlobal(byteLength);

        try
        {
            var copiedLength = ImmGetCompositionString(himc, index, buffer, byteLength);

            return copiedLength <= 0 ?
                       null :
                       Marshal.PtrToStringUni(buffer, copiedLength / sizeof(char));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int? ReadCompositionCursorPosition(nint himc)
    {
        var cursorPosition = ImmGetCompositionString(himc, GCS_CURSORPOS, nint.Zero, 0);

        return cursorPosition < 0 ?
                   null :
                   cursorPosition;
    }

    private static TextPresenter? FindTextPresenter(TextBox textBox) =>
        textBox.GetVisualDescendants()
               .OfType<TextPresenter>()
               .FirstOrDefault();

    private static TextBox? GetEditableFocusedTextBox(Window window)
    {
        if (window.FocusManager.GetFocusedElement() is not TextBox textBox)
            return null;

        if (textBox.IsReadOnly || !textBox.IsEnabled || textBox.PasswordChar != '\0' || !InputMethod.GetIsInputMethodEnabled(textBox))
            return null;

        return textBox;
    }

    private sealed class WindowIMEAttachment
    {
        private readonly Window window;
        private readonly nint   hwnd;

        private readonly EventHandler<FocusChangedEventArgs>       gotFocusHandler;
        private readonly EventHandler<FocusChangedEventArgs>       lostFocusHandler;
        private readonly EventHandler<PointerPressedEventArgs>     pointerPressedHandler;
        private readonly EventHandler?                             activatedHandler;
        private readonly Win32Properties.CustomWndProcHookCallback wndProcHandler;

        private bool isAttached;
        private bool isComposing;

        public WindowIMEAttachment(Window window)
        {
            this.window = window;
            hwnd        = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;

            gotFocusHandler       = OnGotFocus;
            lostFocusHandler      = OnLostFocus;
            pointerPressedHandler = OnPointerPressed;
            activatedHandler      = OnActivated;
            wndProcHandler        = OnWndProc;
        }

        public void Attach()
        {
            if (isAttached || hwnd == nint.Zero)
                return;

            isAttached = true;
            window.AddHandler(InputElement.GotFocusEvent,       gotFocusHandler,       RoutingStrategies.Bubble, true);
            window.AddHandler(InputElement.LostFocusEvent,      lostFocusHandler,      RoutingStrategies.Bubble, true);
            window.AddHandler(InputElement.PointerPressedEvent, pointerPressedHandler, RoutingStrategies.Tunnel, true);
            window.Activated += activatedHandler;
            Win32Properties.AddWndProcHookCallback(window, wndProcHandler);
        }

        public void Detach(object? sender, EventArgs e)
        {
            window.Closed -= Detach;
            window.RemoveHandler(InputElement.GotFocusEvent,       gotFocusHandler);
            window.RemoveHandler(InputElement.LostFocusEvent,      lostFocusHandler);
            window.RemoveHandler(InputElement.PointerPressedEvent, pointerPressedHandler);
            window.Activated -= activatedHandler;
            Win32Properties.RemoveWndProcHookCallback(window, wndProcHandler);
            Unregister(window);
        }

        private void OnActivated(object? sender, EventArgs e) =>
            ScheduleEnsureIMEContext();

        private void OnGotFocus(object? sender, FocusChangedEventArgs e)
        {
            if (e.NewFocusedElement is TextBox)
                ScheduleEnsureIMEContext();
        }

        private void OnLostFocus(object? sender, FocusChangedEventArgs e)
        {
            if (e.OldFocusedElement is not TextBox textBox)
                return;

            isComposing = false;
            ResetPreeditText(textBox);
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e) =>
            ScheduleEnsureIMEContext();

        private void ScheduleEnsureIMEContext() =>
            Dispatcher.UIThread.Post(EnsureIMEContext, DispatcherPriority.Background);

        private void EnsureIMEContext()
        {
            var textBox = GetEditableFocusedTextBox(window);

            if (textBox is null)
                return;

            if (!isComposing)
                ResetPreeditText(textBox);

            var himc = ImmGetContext(hwnd);

            if (himc == nint.Zero)
            {
                _ = ImmAssociateContextEx(hwnd, nint.Zero, IACE_DEFAULT);
                return;
            }

            _ = ImmReleaseContext(hwnd, himc);
        }

        private nint OnWndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled) =>
            msg switch
            {
                WM_IME_STARTCOMPOSITION => HandleCompositionStart(hWnd, ref handled),
                WM_IME_COMPOSITION      => HandleComposition(hWnd, lParam, ref handled),
                WM_IME_ENDCOMPOSITION   => HandleCompositionEnd(ref handled),
                _                       => nint.Zero
            };

        private nint HandleCompositionStart(nint hWnd, ref bool handled)
        {
            var textBox = GetEditableFocusedTextBox(window);

            if (textBox is null)
                return nint.Zero;

            isComposing = true;
            SetPreeditText(textBox, null, null);
            UpdateCandidateWindow(hWnd, textBox);
            handled = true;

            return nint.Zero;
        }

        private nint HandleComposition(nint hWnd, nint lParam, ref bool handled)
        {
            var textBox = GetEditableFocusedTextBox(window);

            if (textBox is null)
                return nint.Zero;

            var himc = ImmGetContext(hWnd);

            if (himc == nint.Zero)
                return nint.Zero;

            try
            {
                var flags        = unchecked((int)lParam.ToInt64());
                var hasResultStr = (flags & GCS_RESULTSTR) != 0;
                var hasCompStr   = (flags & GCS_COMPSTR)   != 0;
                var hasCursorPos = (flags & GCS_CURSORPOS) != 0;

                if (flags == 0)
                {
                    SetPreeditText(textBox, null, null);
                    handled = true;

                    return nint.Zero;
                }

                if (hasResultStr)
                {
                    var result = ReadCompositionString(himc, GCS_RESULTSTR);

                    SetPreeditText(textBox, null, null);

                    if (!string.IsNullOrEmpty(result))
                        CommitText(textBox, result);
                }

                if (hasCompStr || (hasCursorPos && !hasResultStr))
                {
                    var composition = hasCompStr ?
                                          ReadCompositionString(himc, GCS_COMPSTR) :
                                          FindTextPresenter(textBox)?.PreeditText;
                    var cursorPosition = hasCursorPos ?
                                             ReadCompositionCursorPosition(himc) :
                                             null;

                    SetPreeditText(textBox, composition, cursorPosition);
                    UpdateCandidateWindow(hWnd, textBox);
                }

                if (hasResultStr || hasCompStr || hasCursorPos)
                    handled = true;
            }
            finally
            {
                _ = ImmReleaseContext(hWnd, himc);
            }

            return nint.Zero;
        }

        private nint HandleCompositionEnd(ref bool handled)
        {
            var textBox = GetEditableFocusedTextBox(window);

            if (textBox is null && !isComposing)
                return nint.Zero;

            isComposing = false;

            if (textBox is not null)
                SetPreeditText(textBox, null, null);

            handled = true;

            return nint.Zero;
        }

        private static void SetPreeditText(TextBox textBox, string? composition, int? cursorPosition)
        {
            var presenter = FindTextPresenter(textBox);

            presenter?.SetCurrentValue(TextPresenter.PreeditTextProperty,               composition);
            presenter?.SetCurrentValue(TextPresenter.PreeditTextCursorPositionProperty, cursorPosition);
        }

        private static void ResetPreeditText(TextBox textBox) =>
            SetPreeditText(textBox, null, null);

        private static void CommitText(TextBox textBox, string text) =>
            textBox.RaiseEvent
            (
                new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Source      = textBox,
                    Text        = text
                }
            );

        private void UpdateCandidateWindow(nint hWnd, TextBox textBox)
        {
            var presenter = FindTextPresenter(textBox);

            if (presenter?.TransformToVisual(window) is not { } matrix)
                return;

            var himc = ImmGetContext(hWnd);

            if (himc == nint.Zero)
                return;

            try
            {
                var rect    = presenter.CursorRectangle.TransformToAABB(matrix);
                var scaling = window.RenderScaling;
                var left    = (int)(rect.X      * scaling);
                var top     = (int)(rect.Y      * scaling);
                var right   = (int)(rect.Right  * scaling);
                var bottom  = (int)(rect.Bottom * scaling);

                var candidateForm = new CANDIDATEFORM
                {
                    Index = 0,
                    Style = (int)CFS_EXCLUDE,
                    CurrentPos = new POINT
                    {
                        X = left,
                        Y = top
                    },
                    Area = new RECT
                    {
                        Left   = left,
                        Top    = top,
                        Right  = right,
                        Bottom = bottom + 1
                    }
                };

                _ = ImmSetCandidateWindow(himc, ref candidateForm);
            }
            finally
            {
                _ = ImmReleaseContext(hWnd, himc);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CANDIDATEFORM
    {
        public int   Index;
        public int   Style;
        public POINT CurrentPos;
        public RECT  Area;
    }

    [LibraryImport("imm32.dll")]
    private static partial nint ImmGetContext(nint hwnd);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmReleaseContext(nint hwnd, nint himc);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmAssociateContextEx(nint hwnd, nint himc, uint flags);

    [LibraryImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
    private static partial int ImmGetCompositionString(nint himc, int index, nint buffer, int bufferLength);

    [LibraryImport("imm32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImmSetCandidateWindow(nint himc, ref CANDIDATEFORM candidateForm);
}
