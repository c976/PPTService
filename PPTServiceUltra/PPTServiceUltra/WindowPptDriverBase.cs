using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Interop.PowerPoint;
using PPTServiceUltra.Collection;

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
			get { return 1; }
		}

		public string PptFilePath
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
			get { return 1; }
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
			if (_isShowing)
			{
				return;
			}
			_currentPage = 1;
			string path = ProcessHelper.GetSlideShowProcessPath();
			if (!string.IsNullOrWhiteSpace(path))
			{
				PptVersionManager.UpdatePptApplicationInfo(path, ProcessHelper.GetPowerPointVersionInfo(path));
			}
			_isShowing = true;
			ShowBegin?.Invoke(this, EventArgs.Empty);
		}

		protected void RaiseShowEndIfNeeded()
		{
			if (!_isShowing)
			{
				return;
			}
			_isShowing = false;
			_hwnd = IntPtr.Zero;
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

		public void NextPage()
		{
			if (SendKey(VkRight))
			{
				RaiseNextSlide();
			}
		}

		public void PreviousPage()
		{
			if (SendKey(VkLeft))
			{
				RaisePreviousSlide();
			}
		}

		public void Exit()
		{
			SendKey(VkEscape);
		}

		public void GotoSlide(int index)
		{
			_currentPage = Math.Max(1, index);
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
	}
}
