using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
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
		/// <summary>
		/// 本场放映的强类型 Slide 列表。
		/// 懒加载：LoadSlides 对每一页做一次后期绑定 COM 调用，页数多时
		///（几十上百页）在 UI 线程上同步执行会明显卡顿（工具栏无响应）。
		///
		/// 加载失败**允许重试**：COM 刚起来时取 Slides 常常还没就绪
		/// （用户实测过页码有延迟），「一次性尝试」会永久失败 → 缩略图永远导不出来。
		/// </summary>
		public List<Slide> Slides
		{
			get
			{
				EnsureSlidesLoaded();
				return _slides;
			}
		}

		/// <summary>
		/// 尝试加载强类型 Slide 列表；取不到不置位标记，允许下次再试。
		/// </summary>
		protected void EnsureSlidesLoaded()
		{
			if (_slides.Count > 0 || _slidesPresentation == null)
			{
				return;
			}
			// 只取第一页，不再 LoadSlides 全量枚举。
			//
			// 原实现每页一次后期绑定 COM 调用（WinEvent 通道 196 页实测明显卡顿）。
			// 现在 Slides 列表的用途只剩 PptAnalyzer 算缩略图宽高比所需的 FirstOrDefault；
			// 缩略图导出本身走各通道自己的后期绑定 ExportThumbnail，不再依赖强类型列表。
			// 取第一页仍保留 Item + 默认成员两次尝试，兼容 Office / WPS。
			object slides = GetProperty(_slidesPresentation, "Slides");
			if (slides == null)
			{
				return;
			}
			object item = GetIndexedProperty(slides, "Item", 1);
			if (item == null)
			{
				item = GetIndexedProperty(slides, "", 1);
			}
			Slide first = item as Slide;
			if (first != null)
			{
				_slides.Add(first);
				_slidesLoadAttempted = true;
			}
		}

		/// <summary>本场放映是否已成功加载过 Slides 列表（失败时保持 false，允许下次再试）。</summary>
		protected bool _slidesLoadAttempted;

		/// <summary>用于懒加载 Slides 的演示文稿对象。</summary>
		protected object _slidesPresentation;

		/// <summary>
		/// 取出演示文稿的强类型 Slide 列表。
		/// 参照 ROT 通道的 LoadSlides：不依赖 as Slides 早期绑定，
		/// 用 1 基索引逐个取 Item，再转成 Slide 供缩略图导出的兜底路径使用。
		/// </summary>
		protected static List<Slide> LoadSlides(object presentation)
		{
			List<Slide> result = new List<Slide>();
			object slides = GetProperty(presentation, "Slides");
			if (slides == null)
			{
				return result;
			}
			try
			{
				int count = ToInt(GetProperty(slides, "Count"));
				for (int index = 1; index <= count; index++)
				{
					object item = GetIndexedProperty(slides, "Item", index);
					if (item == null)
					{
						continue;
					}
					Slide slide = item as Slide;
					if (slide != null)
					{
						result.Add(slide);
					}
				}
			}
			catch
			{
				// 取不到就返回已取到的部分，不影响其它功能。
			}
			return result;
		}

		/// <summary>
		/// 后期绑定取属性；取不到返回 null。
		/// </summary>
		protected static object GetProperty(object target, string name)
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

		/// <summary>
		/// 取带索引的 COM 属性（如 Slides.Item(1)）。
		/// Item 是**带索引的属性**，必须用 BindingFlags.InvokeMethod 调用；
		/// 用 GetProperty + 索引参数在部分 Office 上会抛 DISP_E_MEMBERNOTFOUND，
		/// 被 catch 吞掉后返回 null → 取不到页对象 → 缩略图兜底路径失效。
		/// 先用 InvokeMethod，失败再退回 GetProperty 兼容个别实现。
		/// </summary>
		protected static object GetIndexedProperty(object target, string name, int index)
		{
			if (target == null)
			{
				return null;
			}
			try
			{
				object result = target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target,
					new object[] { index });
				if (result != null)
				{
					return result;
				}
			}
			catch
			{
				// 退回 GetProperty 试一次。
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

		/// <summary>把对象转成 int；失败返回 0。</summary>
		protected static int ToInt(object value)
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

		public virtual string PptFilePath
		{
			get { return string.Empty; }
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
			// 新的一场放映：先把页码重置为 1，再去读 COM 的真实页码。
			// 顺序至关重要 —— 必须先无条件归 1，再用本轮读到的值覆盖：
			//   - COM 还没就绪、读不到 → 保持 1，不再残留上一场旧页码；
			//   - 读到了有效值 → 用真实页码覆盖 1。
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

		public virtual void ResetPageState()
		{
			_slidesCount = 1;
			_currentPage = 1;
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
