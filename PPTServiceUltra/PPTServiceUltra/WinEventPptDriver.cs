using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;

namespace PPTServiceUltra
{
	/// <summary>
	/// 窗口事件检测通道：用 WinEvent 钩子感知放映窗口出现/消失/前台变化，
	/// 用低层键盘钩子识别放映中的前后翻页，并用定时器兜底检查进程退出。
	/// 与 COM / ROT 完全独立，不读取演示文稿对象，缩略图导出不支持。
	/// </summary>
	internal sealed class WinEventPptDriver : WindowPptDriverBase
	{
		private const uint EventSystemForeground = 0x0003;
		private const uint EventObjectShow = 0x8002;
		private const uint EventObjectHide = 0x8003;
		private const uint EventObjectDestroy = 0x8005;
		private const uint WineventOutofcontext = 0x0000;
		private const int WhKeyboardLl = 13;
		private const int WmKeyDown = 0x0100;
		private const int VkLeft = 0x25;
		private const int VkPrior = 0x21;
		private const int VkRight = 0x27;
		private const int VkNext = 0x22;

		private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd,
			int idObject, int idChild, uint eventThread, uint eventTime);

		private delegate IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam);

		private readonly List<IntPtr> _winEventHooks = new List<IntPtr>();
		private IntPtr _keyboardHook;
		private WinEventProc _winEventProc;
		private KeyboardProc _keyboardProc;

		protected override IntPtr FindShowWindow()
		{
			return ProcessHelper.FindSlideShowWindow();
		}

		protected override void OnStart()
		{
			_winEventProc = OnWinEvent;
			_winEventHooks.Add(SetWinEventHook(EventSystemForeground, EventSystemForeground,
				IntPtr.Zero, _winEventProc, 0, 0, WineventOutofcontext));
			_winEventHooks.Add(SetWinEventHook(EventObjectShow, EventObjectHide,
				IntPtr.Zero, _winEventProc, 0, 0, WineventOutofcontext));
			_winEventHooks.Add(SetWinEventHook(EventObjectDestroy, EventObjectDestroy,
				IntPtr.Zero, _winEventProc, 0, 0, WineventOutofcontext));

			_keyboardProc = OnKeyboardEvent;
			_keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, GetModuleHandle(null), 0);
		}

		protected override void OnStop()
		{
			foreach (IntPtr hook in _winEventHooks)
			{
				if (hook != IntPtr.Zero)
				{
					UnhookWinEvent(hook);
				}
			}
			_winEventHooks.Clear();
			_winEventProc = null;

			if (_keyboardHook != IntPtr.Zero)
			{
				UnhookWindowsHookEx(_keyboardHook);
				_keyboardHook = IntPtr.Zero;
			}
			_keyboardProc = null;
		}

		private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
			int idObject, int idChild, uint eventThread, uint eventTime)
		{
			Application current = Application.Current;
			if (current == null)
			{
				return;
			}
			current.Dispatcher.BeginInvoke(new Action(PollOnce));
		}

		private IntPtr OnKeyboardEvent(int code, IntPtr wParam, IntPtr lParam)
		{
			if (code >= 0 && wParam == (IntPtr)WmKeyDown && IsShowForeground())
			{
				int virtualKey = Marshal.ReadInt32(lParam);
				if (virtualKey == VkRight || virtualKey == VkNext)
				{
					RaiseNextSlide();
				}
				else if (virtualKey == VkLeft || virtualKey == VkPrior)
				{
					RaisePreviousSlide();
				}
			}
			return CallNextHookEx(_keyboardHook, code, wParam, lParam);
		}

		private bool IsShowForeground()
		{
			if (_hwnd == IntPtr.Zero)
			{
				return false;
			}
			IntPtr foreground = GetForegroundWindow();
			if (foreground == IntPtr.Zero)
			{
				return false;
			}
			uint foregroundPid;
			uint showPid;
			GetWindowThreadProcessId(foreground, out foregroundPid);
			GetWindowThreadProcessId(_hwnd, out showPid);
			return foregroundPid != 0 && foregroundPid == showPid;
		}

		[DllImport("user32.dll")]
		private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
			WinEventProc callback, uint idProcess, uint idThread, uint flags);

		[DllImport("user32.dll")]
		private static extern bool UnhookWinEvent(IntPtr hook);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern IntPtr SetWindowsHookEx(int idHook, KeyboardProc callback, IntPtr module, uint threadId);

		[DllImport("user32.dll")]
		private static extern bool UnhookWindowsHookEx(IntPtr hook);

		[DllImport("user32.dll")]
		private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern IntPtr GetForegroundWindow();

		[DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

		[DllImport("kernel32.dll", CharSet = CharSet.Auto)]
		private static extern IntPtr GetModuleHandle(string moduleName);
	}
}
