using System.Text;
using System.IO;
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


		private DispatcherTimer _pollTimer;
		private EventHandler _pollHandler;
		private object _app;
		// 绑定的 Application 及其产品归属。
		// 产品归属由**绑它用的 ProgID** 决定（参照 ClassroomAnnotation 的 AppId：
		// PowerPoint.Application → Office，KWPP/WPP.Application → WPS），
		// 不依赖安装路径——WPS 装在自定义目录时路径判断会失效。
		private struct BoundApp
		{
			public object Application;
			public bool IsWps;
		}

		private readonly List<BoundApp> _apps = new List<BoundApp>();
		private object _presentation;
		private object _slideShowWindow;
		// 本场放映的强类型 Slide 列表：供 ExportOneThumbnail 的兜底路径使用。
		private readonly List<Slide> _slides = new List<Slide>();
		// 本场放映是否已尝试加载过 Slides 列表。
		// LoadSlides 对每一页做一次 COM 调用，页数多时在 UI 线程上同步执行会卡顿，
		// 所以必须懒加载且每场最多一次（见 Slides 属性的说明）。
		private bool _slidesLoadAttempted;
		// 本场放映是否已初始化过缩略图分析器。
		// 本方法每轮轮询都会走到，反复调 InitPptAnalyzer 会重置
		// 「已分析页」缓存字典，导致缩略图反复重导、面板只见占位图。
		private bool _analyzerInitialized;
		private bool _started;
		private bool _isShowing;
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
			// 懒加载 + **可重试**：LoadSlides 会对每一页做一次后期绑定 COM 调用，
			// 页数多时（几十上百页）在 UI 线程上同步执行会明显卡顿
			//（表现为工具栏与设置窗口无响应），所以不能每轮轮询都加载。
			//
			// 但也不能像历史实现那样「每场只试一次」：COM 刚起来时取 Slides
			// 常常还没就绪（页码有延迟），一次失败就再也不重试 → 缩略图永远导不出来。
			// 所以失败就允许下次再试（见 EnsureSlidesLoaded）。
			//
			// 缩略图导出的主路径 ExportThumbnail 走 _presentation 的 Slides 集合
			//（后期绑定），不依赖本列表；本列表只是导不出时的兜底。
			get
			{
				EnsureSlidesLoaded();
				return _slides;
			}
		}

		/// <summary>
		/// 尝试加载强类型 Slide 列表；失败不置位标记，允许下次再试。
		/// </summary>
		private void EnsureSlidesLoaded()
		{
			if (_slides.Count > 0 || _presentation == null)
			{
				return;
			}
			// 只取第一页：LoadSlides 每页一次后期绑定 COM 调用，196 页时
			// RetryThumbnailSize 每轮 FirstOrDefault 都会触发全量枚举，UI 线程明显卡顿。
			// Slides 列表现在只用于算缩略图宽高比；缩略图导出走本类的后期绑定 ExportThumbnail。
			object slides = GetProperty(_presentation, "Slides");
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
			set
			{
				_pointerType = value;
				// 非自实现批注下，笔/橡皮靠 Office / WPS **原生**指针实现，
				// 必须真正把 View.PointerType 写进演示程序，只改本地字段没有作用
				// （COM 与 ROT 通道都是这么做的）。
				// 参照 RotPptDriver 的做法：取 View 后用 SetProperty 写属性。
				object view = GetProperty(_slideShowWindow, "View");
				if (view == null)
				{
					return;
				}
				try
				{
					view.GetType().InvokeMember("PointerType", BindingFlags.SetProperty, null, view,
						new object[] { (int)value });
				}
				catch (Exception ex)
				{
					Log.WriteDebug("ComPlus set PointerType failed: " + ex.Message);
				}
			}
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
			try
			{
				PollOnceCore();
			}
			catch (Exception ex)
			{
				// 轮询里的任何异常都不能打死定时器，否则整条通道再也不会更新状态。
				Log.WriteError("ComPlusPptDriver PollOnce failed: " + ex);
			}
		}

		private void PollOnceCore()
		{
			// 全量导出期间 Slide.Export 正占演示程序主线程，跳过本轮全部重 COM 探测
			// （BindApplications / GetProperty / 页码 / 页数 / 缩略图初始化），
			// 只保留窗口判活：标题+进程名查找是纯窗口 API，不碰 COM。
			// 窗口消失照常发 ShowEnd，避免导出期间结束放映被漏掉导致 IsShowing 卡死。
			if (PptAnalyzer.IsExportingAll)
			{
				IntPtr exportHwnd = FindShowWindowByShowTitle();
				if (exportHwnd == IntPtr.Zero)
				{
					RaiseShowEndIfNeeded();
					_slideShowWindow = null;
				}
				return;
			}
			// 参照同类实现：每次都重新取 Application，不长期持有缓存的 RCW。
			// 原因：本机 COM 损坏时，早先缓存的 RCW 会因共享身份计数被提前释放，
			// 后续再访问同一对象会报"COM 对象已分离"→ 放映窗口永远取不到、
			// 工具栏不显示。现取现用与同类实现行为一致，也不会被脏 RCW 拖累。
			_apps.Clear();
			BindApplications();

			// 参照同类实现：Office 与 WPS 各自独立持有 dispatch，放映状态以
			// SlideShowWindows 为准。谁有放映窗口就用谁，避免绑错应用。
			object activeApp = null;
			object window = null;
			bool activeIsWps = false;
			foreach (BoundApp candidate in _apps)
			{
				object candidateWindow = GetSlideShowWindow(candidate.Application);
				if (candidateWindow != null)
				{
					activeApp = candidate.Application;
					activeIsWps = candidate.IsWps;
					window = candidateWindow;
					break;
				}
			}
			if (activeApp == null || window == null)
			{
				// COM 拿不到放映窗口时（同款兜底），用本通道自建的窗口查找兜住显示，
				// 页码仍是 1/1，但不会出现"COM增强通道完全没反应"的情况。
				// 查找只认「放映特征标题」，并要求窗口属于演示程序进程：
				// 公共检测的「接近全屏 + 有 Owner」判据会把最大化的编辑窗口
				// （WPS 演示 / PowerPoint 编辑窗口最大化后占满整屏）误判成放映窗口，
				// 工具栏于是绑到编辑窗口上、层级错乱。参考 ROT 通道的做法，这里不动公共代码。
				IntPtr fallbackHwnd = FindShowWindowByShowTitle();
				if (fallbackHwnd == IntPtr.Zero)
				{
					fallbackHwnd = FindShowWindowByShowTitleAndFile(CurrentFileName());
				}
				if (fallbackHwnd == IntPtr.Zero)
				{
					RaiseShowEndIfNeeded();
					_slideShowWindow = null;
					return;
				}
				ProcessHelper.SetCurrentShowWindow(fallbackHwnd);
				if (!_isShowing)
				{
					_isShowing = true;
					_hwnd = fallbackHwnd;
					if (ShowBegin != null)
					{
						ShowBegin(this, EventArgs.Empty);
					}
				}
				return;
			}
			_app = activeApp;
			// 反射取到的 RCW 与 Application 的 RCW 共享身份，不能随手 Release，
			// 否则后续再取同一对象会报"COM 对象已分离"。这里只替换引用。
			_slideShowWindow = window;

			object presentation = GetProperty(window, "Presentation");
			if (presentation != null)
			{
				_presentation = presentation;
				// 不在每轮轮询里重置 Slides 缓存：旧写法每轮清一次，
				// PptAnalyzer.RetryThumbnailSize() 再取 FirstOrDefault() 就会
				// 反复触发 LoadSlides（196 页 = 196 次 COM 调用/轮，UI 线程卡顿）。
				// 缓存只在每场放映首次初始化时重置一次（见 !_analyzerInitialized 分支）。
			}

			// 初始化缩略图分析器：设置缩略图保存目录并初始化「已分析页」字典。
			// 与 ROT 通道的 BeginShow 保持一致 —— 之前只有 ROT 与 COM 通道调过，
			// 本通道漏掉 → ThumbnailFilePath 为空 / 缓存字典是别的演示文稿的，
			// ExportOneThumbnail 无处可写、导出的页也不被记录，
			// 表现为「本通道缩略图出不来，ROT 正常」。
			//
			// 「每场只做一次」的保护**不能**用「一次性尝试」：COM 刚起来时
			// 取 FullName 常还没就绪（用户实测过页码有延迟），一次失败就永不重试 →
			// 缩略图永远导不出来。这里改成失败就允许下轮再试。
			if (!_analyzerInitialized)
			{
				// 每场放映只重置一次 Slide 缓存：换 PPT 时不会沿用上一场的第一页，
				// 之后整场复用，避免每轮轮询重建 RCW / 全量枚举。
				_slides.Clear();
				_slidesLoadAttempted = false;
				string beginFilePath = GetStringProperty(_presentation, "FullName");
				if (!string.IsNullOrWhiteSpace(beginFilePath))
				{
					// 每场放映都重新导出缩略图：PPT 可能被编辑过（改完保存再放映），
					// 复用上一场的成品图会显示旧内容。
					PptAnalyzer.ResetForNewShow(beginFilePath);
					PptAnalyzer.InitPptAnalyzer(beginFilePath);
					_analyzerInitialized = true;
				}
			}
			else
			{
				// 尺寸比例在 COM 就绪较晚时算不出来（Slides 为空），
				// 这里每轮都补算一次，直到拿到正确的宽高比。
				PptAnalyzer.RetryThumbnailSize();
			}

			IntPtr hwnd = ToIntPtr(GetProperty(window, "HWND"));
			if (hwnd == IntPtr.Zero)
			{
				// 本机实测：Office 的 SlideShowWindow.HWND 属性返回 0，但放映窗口
				// 实际存在（类名 screenClass、标题「PowerPoint 幻灯片放映」）。
				// HWND 拿不到时用窗口检测兜底，并校验窗口所属软件与绑定的
				// Application 一致，避免装到另一个软件的窗口上。
				hwnd = ResolveShowWindowByDetection(activeIsWps);
			}
			if (hwnd != IntPtr.Zero)
			{
				_hwnd = hwnd;
				// 记录本场放映窗口：区分 Office / WPS 靠它的进程名。
				ProcessHelper.SetCurrentShowWindow(hwnd);
			}

			int total = GetSlidesCount(_presentation);
			if (total > 0)
			{
				_slidesCount = total;
			}
			// 【新放映先清上一轮页码，再去读】必须在读 COM 之前判定：
			// COM 从上一场切到新场有 2~3 秒延迟，期间 GetCurrentShowPosition 读到的
			// 是**上一场残留的页码**（如上一场停在第 37 页），不是 0。
			// 之前的问题正是：先把 37 写进 _currentPage，才进 !_isShowing 分支，
			// 于是新一轮一开始工具栏就显示 37（用户实测「没更新、还是上一次的值」）。
			// 现在新放映先无条件归 1 并发 ShowBegin（UI 立即显示 1），
			// 然后才读 COM；读不到就保持 1，读到有效值才覆盖。
			bool isNewShow = !_isShowing;
			if (isNewShow)
			{
				_currentPage = 1;
				_isShowing = true;
				if (ShowBegin != null)
				{
					ShowBegin(this, EventArgs.Empty);
				}
			}

			// 归 1 之后再去读 COM：读到有效值就覆盖，读不到就保持 1。
			int page = GetCurrentShowPosition(_slideShowWindow);
			if (page > 0)
			{
				// 新放映本轮不误发翻页事件（这不是用户翻页），但页码照样更新。
				if (!isNewShow && page != _currentPage && NextSlide != null)
				{
					NextSlide(this, EventArgs.Empty);
				}
				_currentPage = page;
			}
		}


		/// <summary>
		/// 参照同类实现：逐个尝试 ProgID / CLSID 拿已运行的 Application，
		/// 全部保留而不是命中一个就停。
		/// </summary>
		private void BindApplications()
		{
			List<Guid> tried = new List<Guid>();
			foreach (string progId in ApplicationProgIds)
			{
				// 产品归属由 ProgID 决定，不用安装路径。
				bool isWps = IsWpsProgId(progId);
				object app = null;
				try
				{
					app = Marshal.GetActiveObject(progId);
					AcceptApplication(app, isWps);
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
					AcceptApplication(app, isWps);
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
				// CLSID 归属：{44720441-…} 是 WPS，{91493441-…} 是 Office。
				bool isWps = text.StartsWith("44720441", StringComparison.OrdinalIgnoreCase);
				object app = GetActiveObjectByClsid(clsid);
				AcceptApplication(app, isWps);
				// 参照同类实现：只用 GetActiveObject 拿已运行的实例，
				// 从不 CoCreateInstance——凭空创建会拉起一个空的 WPS/PowerPoint 进程，
				// 既不解决本机 COM 事件不触发的问题，还会干扰进程判定。
			}
		}

		private void AcceptApplication(object app, bool isWps)
		{
			if (app == null)
			{
				return;
			}
			// 有效性校验：Path 为空说明这不是一个真正的演示程序对象。
			// 新版 WPS 同时注册了新旧两个 ProgID（KWPP.Application / WPP.Application，
			// 两者 LocalServer32 都指向同一个 wpp.exe），用旧 ProgID 绑出来的是
			// 不完整的壳：Path 空、Version 是假的 8.1、ActivePresentation 为空。
			// 这种壳会污染"谁在放映"的判断，必须丢弃。
			// 老版本 WPS 上 WPP.Application 绑出的是有真实 Path 的对象，仍可正常使用。
			string appPath = GetStringProperty(app, "Path");
			if (string.IsNullOrWhiteSpace(appPath))
			{
				Log.WriteDebug("ComPlus skipped application without path: name=" +
					GetStringProperty(app, "Name") + " version=" + GetStringProperty(app, "Version"));
				return;
			}
			// 参照同类实现：Application 对象本身就要缓存下来，放映状态另外用
			// SlideShowWindows 判定。WPS 空壳对象里 ActivePresentation 可能为空，
			// 如果这里一并拒绝，就永远绑不上，表现为"COM增强通道完全没反应"。
			if (ContainsSameApp(app))
			{
				// 同一 COM 身份的 RCW 不能在这里 Release：会和缓存里的 RCW 共享计数，
				// 提前释放会导致后续访问报"COM 对象已分离"。直接丢弃即可。
				return;
			}
			BoundApp entry;
			entry.Application = app;
			entry.IsWps = isWps;
			_apps.Add(entry);
			Log.WriteDebug("ComPlus bound application: " + GetStringProperty(app, "Name") +
				" path=" + appPath + " isWps=" + isWps);

			object presentation = GetProperty(app, "ActivePresentation");
			if (presentation == null)
			{
				// WPS 空壳对象里 ActivePresentation 可能为空，但 SlideShowWindows 有计数时
				// 仍说明它在放映，取窗口里的 Presentation 顶上。
				object windows = GetProperty(app, "SlideShowWindows");
				int count = ToInt(GetProperty(windows, "Count"));
				if (count > 0)
				{
					object window = GetIndexedProperty(windows, "Item", 1);
					if (window != null)
					{
						presentation = GetProperty(window, "Presentation");
					}
				}
			}
			if (presentation != null)
			{
				_presentation = presentation;
			}
			ProcessHelper.UpdatePptVersionFromApplication(
				GetStringProperty(app, "Path"), GetStringProperty(app, "Version"));
		}

		private bool ContainsSameApp(object app)
		{
			foreach (BoundApp existing in _apps)
			{
				IntPtr left = IntPtr.Zero;
				IntPtr right = IntPtr.Zero;
				try
				{
					if (!Marshal.IsComObject(existing.Application) || !Marshal.IsComObject(app))
					{
						continue;
					}
					left = Marshal.GetIUnknownForObject(existing.Application);
					right = Marshal.GetIUnknownForObject(app);
					if (left == right)
					{
						return true;
					}
				}
				catch
				{
					// 比较失败按不同对象处理。
				}
				finally
				{
					if (left != IntPtr.Zero)
					{
						Marshal.Release(left);
					}
					if (right != IntPtr.Zero)
					{
						Marshal.Release(right);
					}
				}
			}
			return false;
		}

		private static object GetActiveObjectByClsid(Guid clsid)
		{
			try
			{
				object instance;
				// oleaut32 的导出名是 GetActiveObject；这里必须显式指定 EntryPoint，
				// 否则会按方法名去找入口点并抛 EntryPointNotFoundException。
				return GetActiveObjectByClsIdNative(ref clsid, IntPtr.Zero, out instance) == 0 ? instance : null;
			}
			catch
			{
				return null;
			}
		}

		[DllImport("ole32.dll", CharSet = CharSet.Unicode)]
		private static extern int CLSIDFromProgID(string progId, out Guid clsid);

		[DllImport("oleaut32.dll", EntryPoint = "GetActiveObject", PreserveSig = true)]
		private static extern int GetActiveObjectByClsIdNative(ref Guid clsid, IntPtr reserved,
			[MarshalAs(UnmanagedType.IUnknown)] out object instance);

		private object GetSlideShowWindow(object app)
		{
			object windows = GetProperty(app, "SlideShowWindows");
			int count = ToInt(GetProperty(windows, "Count"));
			if (count <= 0)
			{
				return null;
			}
			// 不释放中间 RCW：它们与 Application 的 RCW 共享 COM 身份，
			// 提前 Release 会出现"COM 对象已分离"。
			// 参照同类实现的 CheckOpenStatus：只认 SlideShowWindows.Count > 0，
			// 不再校验页码——本机 COM 损坏时 View/Presentation 都可能读不到，
			// 加了校验反而把真正的放映窗口判成无效，工具栏就不显示。
			return GetIndexedProperty(windows, "Item", 1);
		}

		private static int GetSlidesCount(object presentation)
		{
			object slides = GetProperty(presentation, "Slides");
			return ToInt(GetProperty(slides, "Count"));
		}

		/// <summary>
		/// 取出本场放映的强类型 Slide 列表。
		///
		/// 参照 ROT 通道的 LoadSlides：不依赖 as Slides 早期绑定，
		/// 用 1 基索引逐个取 Item，再转成 Slide 供缩略图导出的兜底路径使用。
		/// 转不动的项直接跳过（并释放中间 RCW）。
		/// </summary>
		private static List<Slide> LoadSlides(object presentation)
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
					else
					{
						SafeRelease(item);
					}
				}
			}
			catch
			{
				// 取不到就返回已取到的部分，不影响其它功能。
			}
			return result;
		}

		private static int GetCurrentShowPosition(object window)
		{
			object view = GetProperty(window, "View");
			// 与同类实现一致：优先 View.Slide.SlideIndex，
			// WPS 对 View.CurrentShowPosition 的支持并不稳定。
			object slide = GetProperty(view, "Slide");
			int page = ToInt(GetProperty(slide, "SlideIndex"));
			if (page == 0)
			{
				page = ToInt(GetProperty(view, "CurrentShowPosition"));
			}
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
			// 这一场结束了：下一场要按新的演示文稿重新初始化缩略图分析器。
			_analyzerInitialized = false;
			ProcessHelper.ClearCurrentShowProcessPath();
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

		/// <summary>
		/// COM 拿不到放映窗口句柄时，用窗口检测兜底找出放映窗口。
		/// 本机实测：Office 的 SlideShowWindow.HWND 返回 0，但放映窗口
		/// 实际存在（类名 screenClass、标题「PowerPoint 幻灯片放映」）。
		///
		/// 归属校验参照 ClassroomAnnotation 的 Native.FindAudience：
		/// 全程只看**窗口所属进程的进程名**（powerpnt / wpp / wps），
		/// 不用安装路径——WPS 装在自定义目录时路径判断会失效。
		/// 本 Application 属于哪个产品由**绑它用的 ProgID** 决定（绑定时已知），
		/// 不需要从 Path 推断。
		/// </summary>
		private IntPtr ResolveShowWindowByDetection(bool appIsWps)
		{
			// 查找方式与 ROT 通道一致：本通道自建「放映特征标题」查找，不走公共检测。
			//
			// 为什么不用公共的 ProcessHelper.FindSlideShowWindow()：
			// 它的「全屏」判据是「接近占满显示器 + 有 Owner 或标题为空」，
			// **最大化**的编辑窗口同样满足（最大化后接近占满屏幕、且带 Owner），
			// 于是编辑窗口被当成放映窗口 → 工具栏绑到编辑窗口上、层级错乱。
			// 放映窗口与编辑窗口的真正区别在标题：编辑窗口标题是
			// 「演示文稿1.pptx - WPS 演示」，不含任何放映特征，天然被排除。
			IntPtr own = FindShowWindowByShowTitle();
			if (own == IntPtr.Zero)
			{
				// 第二级：标题同时含「放映特征」与本场演示文稿文件名（ROT 通道同思路）。
				own = FindShowWindowByShowTitleAndFile(CurrentFileName());
			}
			if (own == IntPtr.Zero)
			{
				return IntPtr.Zero;
			}
			string windowProcessName = ProcessHelper.GetProcessNameByWindow(own);
			if (string.IsNullOrWhiteSpace(windowProcessName))
			{
				return own;
			}
			// 检测到的窗口与本 Application 必须同产品：
			// 同为 powerpnt（Office），或同为 wpp/wps（WPS）。
			bool windowIsOffice = ProcessHelper.IsOfficeProcessName(windowProcessName);
			bool windowIsWps = ProcessHelper.IsWpsProcessName(windowProcessName);
			if (!windowIsOffice && !windowIsWps)
			{
				// 进程名识别不出来时不做校验，直接采用。
				return own;
			}
			bool sameProduct = appIsWps ? windowIsWps : windowIsOffice;
			return sameProduct ? own : IntPtr.Zero;
		}

		/// <summary>
		/// 按「放映特征标题」查找放映窗口（本通道自建，不依赖公共检测）。
		///
		/// WPS 放映窗口实测标题：WPS Presentation Slide Show - [演示文稿1.pptx]
		/// Office 放映窗口实测标题：PowerPoint 幻灯片放映  -   演示文稿1
		/// 编辑窗口标题：演示文稿1.pptx - WPS 演示 / Microsoft PowerPoint - 演示文稿1
		/// —— 编辑窗口不含任何放映特征，天然被排除。
		///
		/// 额外要求窗口属于演示程序进程（powerpnt / wpp / wps）：
		/// 「播放」是常见词，别的软件的窗口标题也可能带（如视频播放器），
		/// 按进程名再筛一道，避免把无关窗口当成放映窗口。
		/// </summary>
		private static IntPtr FindShowWindowByShowTitle()
		{
			IntPtr candidate = IntPtr.Zero;
			EnumWindows(delegate(IntPtr handle, IntPtr parameter)
			{
				try
				{
					if (candidate != IntPtr.Zero || !WindowsApi.IsWindowVisible(handle))
					{
						return true;
					}
					string title = ReadWindowTitle(handle);
					if (string.IsNullOrWhiteSpace(title) || !LooksLikeShowWindowTitle(title))
					{
						return true;
					}
					if (!IsPresentationProcessWindow(handle))
					{
						return true;
					}
					candidate = handle;
				}
				catch
				{
					// 单个窗口枚举失败不影响其它窗口。
				}
				return true;
			}, IntPtr.Zero);
			return candidate;
		}

		/// <summary>
		/// 第二级查找：标题同时含「放映特征」与本场演示文稿文件名。
		/// 与 ROT 通道的 FindShowWindowByOwnMatch 同一思路：
		/// 多个候选窗口时用文件名锁定本场放映的那一个。
		/// </summary>
		private static IntPtr FindShowWindowByShowTitleAndFile(string fileName)
		{
			if (string.IsNullOrWhiteSpace(fileName))
			{
				return IntPtr.Zero;
			}
			string fileNameNoExt = Path.GetFileNameWithoutExtension(fileName);
			IntPtr candidate = IntPtr.Zero;
			EnumWindows(delegate(IntPtr handle, IntPtr parameter)
			{
				try
				{
					if (candidate != IntPtr.Zero || !WindowsApi.IsWindowVisible(handle))
					{
						return true;
					}
					string title = ReadWindowTitle(handle);
					if (string.IsNullOrWhiteSpace(title) || !LooksLikeShowWindowTitle(title))
					{
						return true;
					}
					bool hasFile = title.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0 ||
						(!string.IsNullOrWhiteSpace(fileNameNoExt) &&
							title.IndexOf(fileNameNoExt, StringComparison.OrdinalIgnoreCase) >= 0);
					if (!hasFile)
					{
						return true;
					}
					candidate = handle;
				}
				catch
				{
					// 单个窗口枚举失败不影响其它窗口。
				}
				return true;
			}, IntPtr.Zero);
			return candidate;
		}

		/// <summary>
		/// 窗口是否属于演示程序进程（powerpnt / wpp / wps）。
		/// 进程名取不出来时一律排除，避免验证不了归属的窗口被标题判据误命中。
		/// </summary>
		private static bool IsPresentationProcessWindow(IntPtr handle)
		{
			string processName = ProcessHelper.GetProcessNameByWindow(handle);
			if (string.IsNullOrWhiteSpace(processName))
			{
				// 取不到进程名：不能确证属于演示程序，排除。
				return false;
			}
			return ProcessHelper.IsOfficeProcessName(processName) ||
				ProcessHelper.IsWpsProcessName(processName);
		}

		/// <summary>当前绑定的演示文稿文件名（不含路径）；取不到时返回空串。</summary>
		private string CurrentFileName()
		{
			try
			{
				string full = GetStringProperty(_presentation, "FullName");
				if (string.IsNullOrWhiteSpace(full))
				{
					return string.Empty;
				}
				return Path.GetFileName(full);
			}
			catch
			{
				return string.Empty;
			}
		}

		/// <summary>标题是否带「放映窗口」特征：统一走严格判据，避免无关窗口误命中。</summary>
		private static bool LooksLikeShowWindowTitle(string title)
		{
			return ProcessHelper.IsSlideShowTitle(title);
		}

		private static string ReadWindowTitle(IntPtr handle)
		{
			int length = GetWindowTextLength(handle);
			if (length <= 0)
			{
				return string.Empty;
			}
			StringBuilder text = new StringBuilder(length + 1);
			GetWindowText(handle, text, text.Capacity);
			return text.ToString();
		}

		/// <summary>
		/// 绑定用的 ProgID 是否属于 WPS。
		/// 参照 ClassroomAnnotation 的 AppId：PowerPoint.Application → Office，
		/// KWPP / KWpp / WPP / Wpp → WPS。与安装路径无关，可正确支持自定义安装目录。
		/// </summary>
		private static bool IsWpsProgId(string progId)
		{
			if (string.IsNullOrEmpty(progId))
			{
				return false;
			}
			return progId.StartsWith("KWPP", StringComparison.OrdinalIgnoreCase) ||
				progId.StartsWith("KWpp", StringComparison.OrdinalIgnoreCase) ||
				progId.StartsWith("WPP", StringComparison.OrdinalIgnoreCase) ||
				progId.StartsWith("Wpp", StringComparison.OrdinalIgnoreCase);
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

		/// <summary>
		/// 设置 Office / WPS 原生笔的颜色。
		/// 与 COM、ROT 通道保持一致：Office 不允许在非画笔态设笔色，
		/// 所以先把指针切成画笔再写颜色。
		/// </summary>
		public void SetPointerColor(int color)
		{
			PointerType = PpSlideShowPointerType.ppSlideShowPointerPen;
			object view = GetProperty(_slideShowWindow, "View");
			if (view == null)
			{
				return;
			}
			try
			{
				object pointerColor = GetProperty(view, "PointerColor");
				if (pointerColor == null)
				{
					return;
				}
				pointerColor.GetType().InvokeMember("RGB", BindingFlags.SetProperty, null, pointerColor,
					new object[] { color });
			}
			catch (Exception ex)
			{
				Log.WriteDebug("ComPlus SetPointerColor failed: " + ex.Message);
			}
			// 不 Release view / pointerColor：它们是通过 Application 反射取出的 RCW，
			// 与 Application 共享 COM 身份计数，提前释放会导致后续再取同一对象
			// 报"COM 对象已分离"。
		}

		/// <summary>从 Office / WPS 读回当前原生笔颜色，供 UI 显示。</summary>
		public void UpdatePointerColor()
		{
			object view = GetProperty(_slideShowWindow, "View");
			object pointerColor = null;
			try
			{
				pointerColor = GetProperty(view, "PointerColor");
				if (pointerColor == null)
				{
					return;
				}
				int rgb = Convert.ToInt32(GetProperty(pointerColor, "RGB"), CultureInfo.InvariantCulture);
				string text = (rgb & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
				Color color = Colors.Red;
				color.R = Convert.ToByte(text.Substring(4, 2), 16);
				color.G = Convert.ToByte(text.Substring(2, 2), 16);
				color.B = Convert.ToByte(text.Substring(0, 2), 16);
				PointerColor = color;
			}
			catch
			{
				// 放映窗口销毁途中取不到颜色属正常情况。
			}
			// 同上：反射取出的 RCW 不 Release。
		}

		/// <summary>
		/// 复位原生笔颜色。本方法由 ShowEnd 调用，此时放映已结束、
		/// _slideShowWindow 可能已失效，此时只复位缓存值，下次放映重新读取。
		/// </summary>
		public void ResetPointerColor()
		{
			Color color = PenSettings.DefaultColor;
			PointerColor = color;
			if (!IsShowing || _slideShowWindow == null)
			{
				return;
			}
			SetPointerColor((color.B << 16) | (color.G << 8) | color.R);
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			_hwnd = hwnd;
		}

		public void ResetPageState()
		{
			_slidesCount = 1;
			_currentPage = 1;
		}

		/// <summary>
		/// 缩略图导出：走 Presentation.Slides 集合的**后期绑定** Export。
		///
		/// 不能用强类型 Slide（早期绑定强转在 WPS 下会失败，集合为空）。
		/// 后期绑定 InvokeMember("Export") 在 Office 与 WPS 下都可用，
		/// 与 ROT 通道的实现一致。
		/// </summary>
		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			if (_presentation == null)
			{
				return false;
			}
			object slidesObject = null;
			object slide = null;
			try
			{
				slidesObject = GetProperty(_presentation, "Slides");
				if (slidesObject == null)
				{
					return false;
				}
				slide = GetIndexedProperty(slidesObject, "Item", slideIndex);
				if (slide == null)
				{
					// WPS 的集合接受具名 "Item"，但 Office 的 Slides 后期绑定有时
					// 只认默认成员（匿名索引器）。再试一次默认成员取页。
					slide = GetIndexedProperty(slidesObject, "", slideIndex);
				}
				if (slide == null)
				{
					return false;
				}
				slide.GetType().InvokeMember("Export", BindingFlags.InvokeMethod, null, slide,
					new object[] { filePath, "jpg", width, height });
				return File.Exists(filePath);
			}
			catch (Exception ex)
			{
				Log.WriteDebug("ComPlus export thumbnail failed at " + slideIndex + ": " + ex.Message);
				return false;
			}
			finally
			{
				SafeRelease(slide);
				SafeRelease(slidesObject);
			}
		}

		private void ReleaseBinding()
		{
			// 参照同类实现：不释放这些反射取出的 RCW。
			// _slideShowWindow / _presentation / _apps 里的对象都是通过
			// Application 反射取出的，与 Application 的 RCW 共享 COM 身份计数。
			// 提前 Release 会让后续再取同一对象报"COM 对象已分离"，
			// 表现为放映窗口取不到、工具栏不显示。只清引用，由 GC 回收。
			_slideShowWindow = null;
			_presentation = null;
			_apps.Clear();
			_app = null;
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

		/// <summary>
		/// 取带索引的 COM 属性（如 SlideShowWindows.Item(1)）。
		///
		/// 关键：Item 是**带索引的属性**，必须用 BindingFlags.InvokeMethod 调用。
		/// 用 GetProperty + 索引参数在本机 Office 上会抛
		/// DISP_E_MEMBERNOTFOUND (0x80020003)，被 catch 吞掉后返回 null，
		/// 于是放映窗口取不到 → 页码读不出、翻页/结束放映全部无效。
		/// （ROT 通道不受影响：它取的是无索引的 ActivePresentation.SlideShowWindow。）
		/// 先用 InvokeMethod，失败再退回 GetProperty 兼容个别实现。
		/// </summary>
		private static object GetIndexedProperty(object target, string name, int index)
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

		private delegate bool WindowEnumerator(IntPtr handle, IntPtr parameter);

		[DllImport("user32.dll")]
		private static extern bool EnumWindows(WindowEnumerator callback, IntPtr parameter);

		[DllImport("user32.dll")]
		private static extern bool IsWindowVisible(IntPtr handle);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowTextLength(IntPtr handle);
	}
}
