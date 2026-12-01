using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// COM 增强通道：分别尝试 WPS（KWpp.Application / Wpp.Application）和
	/// Office（PowerPoint.Application）的自动化对象，直接读取放映状态和页码。
	/// 与窗口态不同：窗口是否存在不是放映真相源，Application/Presentation 属性才是。
	/// </summary>
	internal sealed class ComPlusPptDriver : IPptDriver
	{
		private const int PollIntervalMs = 200;

		private static readonly string[] ApplicationProgIds =
		{
			"KWpp.Application", "Wpp.Application", "PowerPoint.Application"
		};

		// 注册表 COM 损坏时 ProgID 可能失效，但 CLSID 直连仍可能拿到已运行实例。
		private static readonly string[] KnownApplicationClsids =
		{
			"44720441-94BF-4940-926D-4F38FECF2A48", // KWpp.Application
			"44720441-94BF-4940-926D-4F38FECF2A47", // Wpp.Application
			"91493441-5A91-11CF-8700-00AA0060263B"  // PowerPoint.Application
		};

		private const uint ClsctxLocalServer = 4;
		private static readonly Guid IidUnknown = new Guid("00000000-0000-0000-C000-000000000046");

		private DispatcherTimer _pollTimer;
		private EventHandler _pollHandler;
		private object _app;
		private object _presentation;
		private object _slideShowWindow;
		private bool _started;
		private bool _isShowing;
		private bool _needRebind;
		private int _slidesCount = 1;
		private int _currentPage = 1;
		private IntPtr _hwnd;
		private Color _pointerColor;
		private PpSlideShowPointerType _pointerType = PpSlideShowPointerType.ppSlideShowPointerArrow;

		public event EventHandler ShowBegin;
		public event EventHandler ShowEnd;
		public event EventHandler NextSlide;

		public bool IsShowing
		{
			get { return _isShowing; }
			set { _isShowing = value; }
		}

		public IntPtr SlideShowWindowIntPtr
		{
			get { return _hwnd; }
		}

		public int SlidesCount
		{
			get { return _slidesCount; }
		}

		public string PptFilePath
		{
			get { return GetStringProperty(_presentation, "FullName"); }
		}

		public List<Slide> Slides
		{
			get { return new List<Slide>(); }
		}

		public PpSlideShowRangeType ShowRangeType
		{
			get { return PpSlideShowRangeType.ppShowAll; }
		}

		public int StartingSlide
		{
			get { return 1; }
		}

		public int EndingSlide
		{
			get { return _slidesCount; }
		}

		public PpSlideShowType? PptShowType
		{
			get { return PpSlideShowType.ppShowTypeSpeaker; }
		}

		public int CurrentShowPosition
		{
			get { return _currentPage; }
		}

		public Color PointerColor
		{
			get { return _pointerColor; }
			set { _pointerColor = value; }
		}

		public PpSlideShowPointerType PointerType
		{
			get { return _pointerType; }
			set { _pointerType = value; }
		}

		public void Initialize()
		{
			if (_started)
			{
				return;
			}
			_started = true;
			_pollTimer = new DispatcherTimer();
			_pollTimer.Interval = TimeSpan.FromMilliseconds(PollIntervalMs);
			_pollHandler = delegate { PollOnce(); };
			_pollTimer.Tick += _pollHandler;
			_pollTimer.Start();
			PollOnce();
		}

		public void Stop()
		{
			if (!_started)
			{
				return;
			}
			_started = false;
			if (_pollTimer != null)
			{
				_pollTimer.Stop();
				if (_pollHandler != null)
				{
					_pollTimer.Tick -= _pollHandler;
					_pollHandler = null;
				}
				_pollTimer = null;
			}
			RaiseShowEndIfNeeded();
			ReleaseBinding();
		}

		private void PollOnce()
		{
			if (!_started)
			{
				return;
			}
			if (_app == null || _needRebind)
			{
				if (!BindApplication())
				{
					RaiseShowEndIfNeeded();
					return;
				}
				_needRebind = false;
			}

			object active = GetProperty(_app, "ActivePresentation");
			if (active == null)
			{
				active = _presentation;
			}
			if (active == null)
			{
				_needRebind = true;
				RaiseShowEndIfNeeded();
				return;
			}
			_presentation = active;

			object window = GetSlideShowWindow();
			if (window == null)
			{
				RaiseShowEndIfNeeded();
				SafeReplaceWindow(null);
				return;
			}
			_slideShowWindow = window;

			IntPtr hwnd = ToIntPtr(GetProperty(window, "HWND"));
			if (hwnd != IntPtr.Zero)
			{
				_hwnd = hwnd;
			}

			int total = GetSlidesCount(_presentation);
			if (total > 0)
			{
				_slidesCount = total;
			}
			int page = GetCurrentShowPosition(_slideShowWindow);
			if (page > 0)
			{
				if (_isShowing && page != _currentPage && NextSlide != null)
				{
					NextSlide(this, EventArgs.Empty);
				}
				_currentPage = page;
			}

			if (!_isShowing)
			{
				_currentPage = page > 0 ? page : 1;
				_isShowing = true;
				if (ShowBegin != null)
				{
					ShowBegin(this, EventArgs.Empty);
				}
			}
		}

		/// <summary>
		/// 依次尝试 WPS 与 Office 的 ProgID；谁持有演示文稿就用谁，WPS 优先于 Office。
		/// </summary>
		private bool BindApplication()
		{
			List<Guid> tried = new List<Guid>();
			foreach (string progId in ApplicationProgIds)
			{
				object app = null;
				try
				{
					app = Marshal.GetActiveObject(progId);
					if (TryAcceptApplication(app))
					{
						return true;
					}
					SafeRelease(app);
				}
				catch
				{
					SafeRelease(app);
				}

				Guid clsid;
				if (CLSIDFromProgID(progId, out clsid) == 0 && !tried.Contains(clsid))
				{
					tried.Add(clsid);
					app = GetActiveObjectByClsid(clsid);
					if (TryAcceptApplication(app))
					{
						return true;
					}
					SafeRelease(app);
				}
			}

			// ProgID 注册表损坏时仍可用固定 CLSID 直接找运行中的 Application。
			foreach (string text in KnownApplicationClsids)
			{
				Guid clsid;
				try
				{
					clsid = new Guid(text);
				}
				catch
				{
					continue;
				}
				if (tried.Contains(clsid))
				{
					continue;
				}
				tried.Add(clsid);
				object app = GetActiveObjectByClsid(clsid);
				if (TryAcceptApplication(app))
				{
					return true;
				}
				SafeRelease(app);

				// Pinco 同款兜底：不把 LocalServer32 读取当作 CoCreateInstance 前置条件。
				// 仅在演示进程存在时创建，避免空闲状态反复拉起 PowerPoint/WPS。
				if (ProcessHelper.HasPowerPointProcess() || ProcessHelper.HasWppProcess())
				{
					app = CreateInstanceByClsid(clsid);
					if (TryAcceptApplication(app))
					{
						return true;
					}
					SafeRelease(app);
				}
			}
			return false;
		}

		private bool TryAcceptApplication(object app)
		{
			if (app == null)
			{
				return false;
			}
			object presentation = GetProperty(app, "ActivePresentation");
			if (presentation == null)
			{
				// WPS / 部分 Office 状态下 ActivePresentation 为空，但 SlideShowWindows 仍可用。
				object windows = GetProperty(app, "SlideShowWindows");
				int count = ToInt(GetProperty(windows, "Count"));
				if (count > 0)
				{
					object window = GetIndexedProperty(windows, "Item", 1) ??
						GetIndexedProperty(windows, string.Empty, 1);
					if (window != null)
					{
						presentation = GetProperty(window, "Presentation");
						SafeRelease(window);
					}
				}
				SafeRelease(windows);
			}
			if (presentation == null)
			{
				return false;
			}
			_app = app;
			_presentation = presentation;
			ProcessHelper.UpdatePptVersionFromApplication(
				GetStringProperty(app, "Path"), GetStringProperty(app, "Version"));
			return true;
		}

		private static object GetActiveObjectByClsid(Guid clsid)
		{
			object instance;
			return GetActiveObjectNative(ref clsid, IntPtr.Zero, out instance) == 0 ? instance : null;
		}

		[DllImport("ole32.dll", CharSet = CharSet.Unicode)]
		private static extern int CLSIDFromProgID(string progId, out Guid clsid);

		[DllImport("oleaut32.dll", PreserveSig = true)]
		private static extern int GetActiveObjectNative(ref Guid clsid, IntPtr reserved,
			[MarshalAs(UnmanagedType.IUnknown)] out object instance);

		[DllImport("ole32.dll", PreserveSig = true)]
		private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
			ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);

		private static object CreateInstanceByClsid(Guid clsid)
		{
			object instance;
			Guid iid = IidUnknown;
			return CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxLocalServer, ref iid, out instance) == 0
				? instance : null;
		}

		private static string ReadLocalServer32(Guid clsid)
		{
			string suffix = @"CLSID\" + clsid.ToString("B") + @"\LocalServer32";
			try
			{
				using (RegistryKey key = Registry.ClassesRoot.OpenSubKey(suffix))
				{
					if (key != null)
					{
						return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
					}
				}
			}
			catch
			{
				// 继续查 32/64 位视图。
			}
			foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
			{
				try
				{
					using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
					{
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\Classes\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
						using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\WOW6432Node\" + suffix))
						{
							if (key != null)
							{
								return Convert.ToString(key.GetValue(string.Empty), CultureInfo.InvariantCulture);
							}
						}
					}
				}
				catch
				{
					// 另一个视图继续尝试。
				}
			}
			return string.Empty;
		}

		private object GetSlideShowWindow()
		{
			object window = GetProperty(_presentation, "SlideShowWindow");
			if (window != null)
			{
				return window;
			}
			object windows = GetProperty(_app, "SlideShowWindows");
			int count = ToInt(GetProperty(windows, "Count"));
			if (count <= 0)
			{
				return null;
			}
			return GetIndexedProperty(windows, "Item", 1) ?? GetIndexedProperty(windows, string.Empty, 1);
		}

		private static int GetSlidesCount(object presentation)
		{
			object slides = GetProperty(presentation, "Slides");
			return ToInt(GetProperty(slides, "Count"));
		}

		private static int GetCurrentShowPosition(object window)
		{
			object view = GetProperty(window, "View");
			int page = ToInt(GetProperty(view, "CurrentShowPosition"));
			if (page == 0)
			{
				page = ToInt(GetProperty(window, "CurrentShowPosition"));
			}
			return page;
		}

		private void RaiseShowEndIfNeeded()
		{
			if (!_isShowing)
			{
				return;
			}
			_isShowing = false;
			_hwnd = IntPtr.Zero;
			if (ShowEnd != null)
			{
				ShowEnd(this, EventArgs.Empty);
			}
		}

		public void NextPage()
		{
			InvokeView("Next");
		}

		public void PreviousPage()
		{
			InvokeView("Previous");
		}

		public void Exit()
		{
			InvokeView("Exit");
		}

		public void GotoSlide(int index)
		{
			object view = GetProperty(_slideShowWindow, "View");
			InvokeMember(view, "GotoSlide", new object[] { index, 0 });
		}

		private void InvokeView(string method)
		{
			object view = GetProperty(_slideShowWindow, "View");
			if (view != null && InvokeMember(view, method, null))
			{
				return;
			}
			InvokeMember(_slideShowWindow, method, null);
		}

		public void SetPointerColor(int color)
		{
		}

		public void UpdatePointerColor()
		{
		}

		public void ResetPointerColor()
		{
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			_hwnd = hwnd;
		}

		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			return false;
		}

		private void SafeReplaceWindow(object window)
		{
			if (_slideShowWindow != null && window != null && !ReferenceEquals(_slideShowWindow, window))
			{
				SafeRelease(_slideShowWindow);
			}
			_slideShowWindow = window;
		}

		private void ReleaseBinding()
		{
			if (_slideShowWindow != null)
			{
				SafeRelease(_slideShowWindow);
				_slideShowWindow = null;
			}
			if (_presentation != null)
			{
				SafeRelease(_presentation);
				_presentation = null;
			}
			if (_app != null)
			{
				SafeRelease(_app);
				_app = null;
			}
		}

		private static object GetProperty(object target, string name)
		{
			if (target == null)
			{
				return null;
			}
			try
			{
				return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);
			}
			catch
			{
				return null;
			}
		}

		private static object GetIndexedProperty(object target, string name, int index)
		{
			if (target == null)
			{
				return null;
			}
			try
			{
				return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target,
					new object[] { index });
			}
			catch
			{
				return null;
			}
		}

		private static bool InvokeMember(object target, string name, object[] args)
		{
			if (target == null)
			{
				return false;
			}
			try
			{
				target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static string GetStringProperty(object target, string name)
		{
			object value = GetProperty(target, name);
			return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
		}

		private static int ToInt(object value)
		{
			if (value == null)
			{
				return 0;
			}
			try
			{
				return Convert.ToInt32(value, CultureInfo.InvariantCulture);
			}
			catch
			{
				return 0;
			}
		}

		private static IntPtr ToIntPtr(object value)
		{
			int raw = ToInt(value);
			return raw == 0 ? IntPtr.Zero : new IntPtr(raw);
		}

		private static void SafeRelease(object value)
		{
			try
			{
				if (value != null && Marshal.IsComObject(value))
				{
					Marshal.ReleaseComObject(value);
				}
			}
			catch
			{
				// 释放失败不影响下一次绑定。
			}
		}
	}
}
