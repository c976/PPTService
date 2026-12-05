using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// 不依赖 COM / ROT 的演示状态驱动公共实现：只按放映窗口维持工具栏生命周期，
	/// 翻页用键盘消息。缩略图导出不支持，由调用方走其它路径。
	/// </summary>
	internal abstract class WindowPptDriverBase : IPptDriver
	{
		private const int PollIntervalMs = 300;
		private const uint VkRight = 0x27;
		private const uint VkLeft = 0x25;
		private const uint VkEscape = 0x1B;

		private bool _started;
		private DispatcherTimer _pollTimer;
		private EventHandler _pollHandler;
		private Color _pointerColor;
		private PpSlideShowPointerType _pointerType = PpSlideShowPointerType.ppSlideShowPointerArrow;

		protected IntPtr _hwnd;
		protected bool _isShowing;
		protected bool _showWindowGone;
		protected bool _hadShowWindow;
		protected int _currentPage = 1;
		protected int _slidesCount = 1;
		protected readonly List<Slide> _slides = new List<Slide>();

		public event EventHandler ShowBegin;
		public event EventHandler ShowEnd;
		public event EventHandler NextSlide;

		/// <summary>自动模式消费“放映窗口消失”边沿，用完后清除。</summary>
		public bool ConsumeShowWindowGone()
		{
			bool gone = _showWindowGone;
			_showWindowGone = false;
			return gone;
		}

		/// <summary>WinEvent 的 COM 页码增强入口；只更新显示数据，不改变窗口态显示/隐藏。</summary>
		protected void ApplyComSlideInfo(int page, int total)
		{
			if (total > 0)
			{
				_slidesCount = total;
			}
			if (page <= 0)
			{
				return;
			}
			if (_isShowing && page != _currentPage)
			{
				_currentPage = page;
				if (NextSlide != null)
				{
					NextSlide(this, EventArgs.Empty);
				}
			}
			else if (!_isShowing)
			{
				_currentPage = page;
			}
		}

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

		/// <summary>
		/// 本场放映的演示文稿路径（基类默认拿不到，返回空串）。
		/// 派生类可覆写：缩略图目录、分享文件名等都要用它。
		/// </summary>
		public virtual string PptFilePath
		{
			get { return string.Empty; }
		}

		public List<Slide> Slides
		{
			get { return _slides; }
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

		/// <summary>
		/// 指针类型（鼠标 / 画笔 / 橡皮）。
		/// 基类的默认实现只改本地字段——非自实现批注模式下 Office / WPS 的原生
		/// 笔与橡皮靠演示程序自己的 View.PointerType 实现，只改本地字段没有作用。
		/// WinEvent 通道会覆写此属性，真正把值写进演示程序。
		/// </summary>
		public virtual PpSlideShowPointerType PointerType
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
			OnStart();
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
			OnStop();
			RaiseShowEndIfNeeded();
		}

		protected virtual void OnStart()
		{
		}

		protected virtual void OnStop()
		{
		}

		protected abstract IntPtr FindShowWindow();

		protected bool IsStarted
		{
			get { return _started; }
		}

		protected void PollOnce()
		{
			if (!_started)
			{
				return;
			}
			try
			{
				PollOnceCore();
			}
			catch (Exception ex)
			{
				// 轮询里的任何异常都不能打死定时器，否则整条通道再也不会更新状态。
				Log.WriteError("WindowPptDriverBase PollOnce failed: " + ex);
			}
		}

		private void PollOnceCore()
		{
			// 先取放映窗口：派生类的实现里含 COM 调用
			// （WinEvent 还要顺带刷新页码/页数）。
			IntPtr hwnd = FindShowWindow();
			if (hwnd == IntPtr.Zero)
			{
				if (_hadShowWindow)
				{
					_showWindowGone = true;
					_hadShowWindow = false;
				}
				RaiseShowEndIfNeeded();
				return;
			}
			_hadShowWindow = true;
			_hwnd = hwnd;
			// 先记住本场放映属于哪个程序，再更新版本信息：
			// 翻页按钮布局（底部/两侧）以这个真实进程为准，不受上一场残留状态影响。
			// 区分 Office / WPS 靠窗口的进程名，与标题语言无关。
			ProcessHelper.SetCurrentShowWindow(hwnd);
			if (_isShowing)
			{
				// 已在放映中：FindShowWindow 已经刷过页码，不必再走下面的初始化。
				return;
			}
			// 新的一场放映：页码先归位到 1，再由本轮读到的真实页码覆盖。
			// 之前这里直接 _currentPage = 1，但 FindShowWindow() 在上面已经把本轮
			// COM 读到的页码写进 _currentPage（ApplyComSlideInfo），这里再归 1
			// 会把刚读到的真实页码覆盖掉；而读到 0 时又保留上一场的旧值
			// （上一场停在第 37 页 → 新一轮先显示 37，等 2~3 秒 COM 通了才跳回 1）。
			// 现在统一：先归 1，再取本轮读到的页码，读到就覆盖。
			_currentPage = 1;
			int beginPage = 0;
			if (TryGetCurrentPage(out beginPage) && beginPage > 0)
			{
				_currentPage = beginPage;
			}
			ProcessHelper.UpdatePptVersionFromSlideShowProcess();
			_isShowing = true;
			ShowBegin?.Invoke(this, EventArgs.Empty);
		}

		/// <summary>
		/// 取本轮放映的当前页码；取不到时返回 false（由调用方决定占位值）。
		/// 默认实现没有 COM 通道可问，返回 false；
		/// WinEvent 通道覆写它，从自己缓存的放映窗口对象里读。
		/// </summary>
		protected virtual bool TryGetCurrentPage(out int page)
		{
			page = 0;
			return false;
		}

		protected void RaiseShowEndIfNeeded()
		{
			if (!_isShowing)
			{
				return;
			}
			_isShowing = false;
			_hwnd = IntPtr.Zero;
			ProcessHelper.ClearCurrentShowProcessPath();
			ShowEnd?.Invoke(this, EventArgs.Empty);
		}

		protected void RaiseNextSlide()
		{
			if (!_isShowing)
			{
				return;
			}
			_currentPage = Math.Max(1, _currentPage + 1);
			NextSlide?.Invoke(this, EventArgs.Empty);
		}

		protected void RaisePreviousSlide()
		{
			if (!_isShowing)
			{
				return;
			}
			_currentPage = Math.Max(1, _currentPage - 1);
			NextSlide?.Invoke(this, EventArgs.Empty);
		}

		private bool SendKey(uint virtualKey)
		{
			if (_hwnd == IntPtr.Zero)
			{
				return false;
			}
			WindowsApi.PostMessage(_hwnd, 0x0100, virtualKey, 0); // WM_KEYDOWN
			WindowsApi.PostMessage(_hwnd, 0x0101, virtualKey, 0); // WM_KEYUP
			return true;
		}

		public virtual void NextPage()
		{
			if (SendKey(VkRight))
			{
				RaiseNextSlide();
			}
		}

		public virtual void PreviousPage()
		{
			if (SendKey(VkLeft))
			{
				RaisePreviousSlide();
			}
		}

		public virtual void Exit()
		{
			SendKey(VkEscape);
		}

		public virtual void GotoSlide(int index)
		{
			_currentPage = Math.Max(1, index);
		}

		public virtual void SetPointerColor(int color)
		{
		}

		public virtual void UpdatePointerColor()
		{
		}

		public virtual void ResetPointerColor()
		{
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			_hwnd = hwnd;
		}

		/// <summary>
		/// 缩略图导出。基类不支持（返回 false），由派生类用后期绑定实现。
		/// </summary>
		public virtual bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			return false;
		}
	}
}
