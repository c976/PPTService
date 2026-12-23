using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Core;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// 兼容调用通道：不依赖 Register/GetActiveObject 那套注册表绑定，
	/// 而是从 Running Object Table 里枚举正在运行的演示程序对象，
	/// 用后期绑定读写属性并驱动放映；放映窗口句柄在 COM 属性取不到时
	/// 退回按窗口标题匹配。用于 COM 注册损坏、或同时装了 WPS 与 Office
	/// 且未勾选兼容选项、导致常规 COM 通道拿不到放映窗口的环境。
	///
	/// 本文件为独立实现，与 COM 通道（ComPptDriver / 原 PptOperator 逻辑）
	/// 不共享状态；两条通道由 PptOperator 按用户选择调度。
	/// </summary>
	internal sealed class RotPptDriver : IPptDriver
	{
		/// <summary>候选应用的可绑定程度，值越大越接近"用户正在观看的放映"。</summary>
		private enum BindRank
		{
			Unusable = 0,
			HasDocument = 1,
			ShowWindowOpen = 2,
			ShowWindowActive = 3
		}

		private const int PollIntervalMs = 500;
		private const int BusyRetryDelayMs = 200;

		// ROT 中演示程序对象可能登记的自动化标识；大小写不敏感，按集合去重。
		private static readonly HashSet<string> AutomationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"KWPP.Application", "Wpp.Application", "WPP.Application", "PowerPoint.Application"
		};

		// 注册表项不完整时用于识别应用对象的两个已知类标识。
		private static readonly HashSet<string> KnownAppClsids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"!{44720441-94BF-4940-926D-4F38FECF2A48}",
			"!{91493441-5A91-11CF-8700-00AA0060263B}"
		};

		// 演示文稿文件的扩展名，按字母序排列便于核对。
		private static readonly HashSet<string> SlideDocumentSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			".dps", ".dpt", ".pot", ".potm", ".potx", ".pps", ".ppsm", ".ppsx", ".ppt", ".pptm", ".pptx"
		};

		private object _app;
		private object _presentation;
		private object _slideShowWindow;
		// 后期绑定拿到的 Slides 集合；ROT 对象强转成早期绑定 Slides 会失败，
		// 缩略图导出必须直接对这个对象调用 Export。
		private object _slidesObject;
		private List<Slide> _slides = new List<Slide>();
		private IntPtr _hwnd;
		private int _slidesCount;
		/// <summary>
		/// 本地记录的指针类型。WPS 的 View 不提供 PointerType 成员，
		/// 读不到时用它兜底，避免工具栏把用户刚选的笔/橡皮复位成鼠标。
		/// </summary>
		private PpSlideShowPointerType _pointerType = PpSlideShowPointerType.ppSlideShowPointerNone;
		private int _currentPage;
		private string _pptFilePath;
		private bool _isShowing;
		// WPS 新版放映时 ROT 对象可能是空壳（ActivePresentation / SlideShowWindows 都为空），
		// 此时只靠窗口标题维持一条「窗口态放映」：能显示工具栏，但页数/翻页用降级实现。
		private bool _windowOnlyShowing;
		private bool _started;
		private bool _needRebind;
		private DateTime _lastActivity = DateTime.MinValue;
		private DispatcherTimer _pollTimer;
		// 放映窗口"从有到无"的边沿标志：即使本通道从未成功 BeginShow（例如切到 ROT 时
		// 放映已开始/结束、ShowEnd 未发出），轮询观测到放映窗口消失也置位，供调度层
		// 在自动模式下据此回切 COM。读取即清除，避免重复触发。
		private bool _showWindowGone;
		private bool _hadShowWindow;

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

		/// <summary>读取并清除"放映窗口刚消失"标志（供自动模式回切 COM 用）。</summary>
		public bool ConsumeShowWindowGone()
		{
			bool gone = _showWindowGone;
			_showWindowGone = false;
			return gone;
		}

		/// <summary>
		/// 任何观测到放映的通道（正常 ROT / 窗口态）结束时都记录一次边沿，
		/// 供自动模式切回 COM；旧的只有 count<=0 一条路径，ROT 空壳/窗口态会漏掉。
		/// </summary>
		private void MarkShowWindowGoneIfNeeded()
		{
			if (!_hadShowWindow)
			{
				return;
			}
			_showWindowGone = true;
			_hadShowWindow = false;
		}

		public string PptFilePath
		{
			get { return _pptFilePath; }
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
			get { return _currentPage < 1 ? 1 : _currentPage; }
		}

		public Color PointerColor { get; set; }

		public PpSlideShowPointerType PointerType
		{
			get
			{
				object view = GetProperty(_slideShowWindow, "View");
				try
				{
					int value = Convert.ToInt32(GetProperty(view, "PointerType"), CultureInfo.InvariantCulture);
					_pointerType = (PpSlideShowPointerType)value;
					return _pointerType;
				}
				catch
				{
					// 读不到时回退到本地记录值。
					// WPS 的 View 根本没有 PointerType 成员（DISP_E_UNKNOWNNAME），
					// 原先这里返回 None，而 MainWindow 的 300ms 定时器会用通道读回的
					// 值刷新工具栏 → 用户刚点的笔/橡皮立刻被复位成「鼠标」，
					// 表现为「笔和橡皮调不出来」。
					return _pointerType;
				}
				finally
				{
					SafeRelease(view);
				}
			}
			set
			{
				_pointerType = value;
				object view = GetProperty(_slideShowWindow, "View");
				try
				{
					SetProperty(view, "PointerType", (int)value);
				}
				catch (Exception ex)
				{
					Log.WriteDebug("RotPptDriver set PointerType failed: " + ex.Message);
				}
				finally
				{
					SafeRelease(view);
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
			_pollTimer.Tick += PollTick;
			_pollTimer.Start();
			Log.WriteDebug("RotPptDriver started");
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
				_pollTimer.Tick -= PollTick;
				_pollTimer = null;
			}
			RaiseShowEndIfNeeded();
			ReleaseBinding(true);
			Log.WriteDebug("RotPptDriver stopped");
		}

		private void PollTick(object sender, EventArgs e)
		{
			SyntacticSugar.TryCatchAction(PollOnce);
		}

		private void PollOnce()
		{
			if (!_started || DebugMode.IsEnabled)
			{
				return;
			}

			// 先让正常 ROT 通道优先：831 及之前 WPS ROT 可绑定时，笔、橡皮、结束放映
			// 都依赖这条通道。窗口态只是 ROT 拿不到放映信息时的兜底，不能反过来抢先。
			// 窗口态用**本通道自有的**放映窗口查找（不限 WPS）：ROT 绑到 Office 时，
			// WPS 在放映也要能接管；反过来 Office 在放映时同样能兜底。
			// 这里不用公共的 ProcessHelper.FindSlideShowWindow()：它在「窗口接近全屏且带 Owner」
			// 时会把最大化的编辑窗口误判成放映窗口，工具栏会绑到编辑窗口且停不下来。
			IntPtr wpsShowHwnd = FindShowWindowForWindowOnly();
			// 全量导出期间 Slide.Export 正占演示程序主线程，跳过本轮全部重 COM 探测
			// （TryBindBestApplication / GetProperty / 页码 / 页数），只保留窗口判活。
			// 窗口消失照常发 ShowEnd + 标记边沿，避免导出期间结束放映被漏掉。
			if (PptAnalyzer.IsExportingAll)
			{
				if (wpsShowHwnd == IntPtr.Zero)
				{
					MarkShowWindowGoneIfNeeded();
					RaiseShowEndIfNeeded();
					_windowOnlyShowing = false;
					_hwnd = IntPtr.Zero;
				}
				return;
			}
			if (_windowOnlyShowing && wpsShowHwnd == IntPtr.Zero)
			{
				MarkShowWindowGoneIfNeeded();
				RaiseShowEndIfNeeded();
				_windowOnlyShowing = false;
				_hwnd = IntPtr.Zero;
			}

			if (_app == null || _needRebind)
			{
				if (_app == null && wpsShowHwnd == IntPtr.Zero && _isShowing)
				{
					MarkShowWindowGoneIfNeeded();
					RaiseShowEndIfNeeded();
				}
				TryBindBestApplication();
				if (_app == null && TryWindowOnlyFallback(wpsShowHwnd))
				{
					return;
				}
				return;
			}

			// 当前演示文稿被换掉（打开其它文件或关闭）时先收尾，再重新绑定。
			object active = GetProperty(_app, "ActivePresentation");
			try
			{
				if (active == null || !AreSameComObject(active, _presentation))
				{
					MarkShowWindowGoneIfNeeded();
					RaiseShowEndIfNeeded();
					ReleaseBinding(false);
					_needRebind = true;
					// 用本通道自有的查找，不要用公共检测的结果：
					// 公共检测在「窗口接近全屏且带 Owner」时会把最大化的编辑窗口
					// 误判成放映窗口，工具栏就会绑到编辑窗口、还停不下来。
					if (TryWindowOnlyFallback(FindShowWindowForWindowOnly()))
					{
						return;
					}
					return;
				}
			}
			finally
			{
				SafeRelease(active);
			}

			int count = GetSlideShowWindowCount(_app);
			if (count <= 0)
			{
				// COM 看不到放映窗口 → 走窗口态兜底。
				// 这里优先用本通道的 835 版标题匹配（wpsShowHwnd 来自公共检测，
				// 在 WPS 下常常找不到），所以先试自有匹配再退回。
				IntPtr windowOnlyHwnd = FindShowWindowForWindowOnly();
				if (TryWindowOnlyFallback(windowOnlyHwnd))
				{
					return;
				}
				MarkShowWindowGoneIfNeeded();
				RaiseShowEndIfNeeded();
				_slideShowWindow = SafeReplace(_slideShowWindow, null);
				return;
			}
			_hadShowWindow = true;
			// 正常 ROT 又能看到放映窗口时，静默结束窗口态并交回 COM 属性驱动。
			// 这里不能发 ShowEnd：PptOperator 会在自动模式下借机把通道切回 COM。
			if (_windowOnlyShowing)
			{
				_windowOnlyShowing = false;
				_isShowing = false;
			}

			object window = GetProperty(_presentation, "SlideShowWindow");
			if (window == null)
			{
				// WPS 的 ROT 对象可能是空壳：有文档、有 SlideShowWindows 计数，
				// 但取不到 SlideShowWindow。此时退回窗口态——只凭放映窗口显示工具栏，
				// 页码用占位值。这是 835/836 就有的能力，不能因为绑上了对象就丢掉。
				if (TryWindowOnlyFallback(wpsShowHwnd))
				{
					return;
				}
				MarkShowWindowGoneIfNeeded();
				RaiseShowEndIfNeeded();
				return;
			}
			if (!AreSameComObject(window, _slideShowWindow))
			{
				SafeRelease(_slideShowWindow);
				_slideShowWindow = window;
				window = null;
			}
			else
			{
				SafeRelease(window);
			}

			int total = GetSlidesCount(_presentation);
			int page = GetCurrentPage(_slideShowWindow);
			if (total > 0)
			{
				_slidesCount = total;
			}
			if (page > 0)
			{
				if (_isShowing && page != _currentPage)
				{
					NextSlide?.Invoke(this, EventArgs.Empty);
				}
				_currentPage = page;
			}

			IntPtr hwnd = ResolveShowWindowHandle();
			if (hwnd != IntPtr.Zero)
			{
				_hwnd = hwnd;
			}

			if (!_isShowing)
			{
				BeginShow();
			}
			else
			{
				_lastActivity = DateTime.Now;
			}
		}

		/// <summary>
		/// 只有正常 ROT 通道拿不到放映信息时才启用窗口态；可绑定的 ROT 放映不受影响。
		/// 门禁只要求「当前不在窗口态」：ROT 绑上了对象但读不到放映窗口/页数时
		/// （WPS 空壳对象的典型表现），窗口态必须能接管，否则工具栏完全不出现。
		/// </summary>
		/// <summary>
		/// 本通道自有的放映窗口查找（**不依赖**公共的 ProcessHelper 检测）。
		///
		/// 为什么不能直接用公共检测：
		/// 公共检测在「窗口接近全屏且带 Owner」时也会判为放映窗口。WPS 放映结束后，
		/// 编辑窗口正好变成最大化（1920x1080）并带 Owner，于是**编辑窗口被当成放映窗口**，
		/// 工具栏被绑到编辑窗口、并在它上面不停闪动（每轮轮询都会重新置顶/激活）。
		///
		/// 这里自己实现：只认「标题明确是放映窗口」的候选，判据是
		/// ① 标题含演示文稿文件名（带或不带扩展名）；
		/// ② 标题带放映特征（WPS Presentation Slide Show / PowerPoint Slide Show /
		///    Slide Show / 放映 / 播放）。
		/// 编辑窗口标题是「演示文稿1.pptx - WPS 演示」，不含放映特征，天然被排除。
		/// 多个候选时取第一个命中的放映窗口（唯一性由「放映特征」保证）。
		/// </summary>
		private IntPtr FindShowWindowForWindowOnly()
		{
			// ① 只按放映特征找：最可靠，不依赖演示文稿文件名。
			//    WPS 放映窗口标题「WPS Presentation Slide Show - [演示文稿1.pptx]」
			//    Office 放映窗口标题「PowerPoint 幻灯片放映  -   演示文稿1」
			//    编辑窗口标题「演示文稿1.pptx - WPS 演示」不含放映特征，天然排除。
			IntPtr byTitle = FindShowWindowByShowTitleOnly();
			if (byTitle != IntPtr.Zero)
			{
				// 对照：公共检测在同一时刻返回的是哪个窗口。
				IntPtr common = ProcessHelper.FindSlideShowWindow();
				if (common != byTitle)
				{
				}
				return byTitle;
			}
			// ② 退到「文件名 + 放映特征」。
			IntPtr byMatch = FindShowWindowByOwnMatch();
			if (byMatch != IntPtr.Zero)
			{
			}
			else
			{
			}
			return byMatch;
		}

		/// <summary>按「文件名 + 放映特征」查找放映窗口（自己实现，不动公共代码）。</summary>
		private IntPtr FindShowWindowByOwnMatch()
		{
			string fileName = string.Empty;
			if (_presentation != null)
			{
				string full = GetStringProperty(_presentation, "FullName");
				if (!string.IsNullOrWhiteSpace(full))
				{
					fileName = Path.GetFileName(full);
				}
			}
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
					if (candidate != IntPtr.Zero || !IsWindowVisible(handle))
					{
						return true;
					}
					string title = ReadWindowTitle(handle);
					if (string.IsNullOrWhiteSpace(title))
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
					// 必须带放映特征，否则编辑窗口（标题含文件名与「WPS 演示」）会被误认。
					if (!LooksLikeShowWindowTitle(title))
					{
						return true;
					}
					candidate = handle;
				}
				catch
				{
				}
				return true;
			}, IntPtr.Zero);
			return candidate;
		}

		/// <summary>只按放映特征查找（没有文件名信息时的退化路径）。</summary>
		private IntPtr FindShowWindowByShowTitleOnly()
		{
			IntPtr candidate = IntPtr.Zero;
			EnumWindows(delegate(IntPtr handle, IntPtr parameter)
			{
				try
				{
					if (candidate != IntPtr.Zero || !IsWindowVisible(handle))
					{
						return true;
					}
					string title = ReadWindowTitle(handle);
					if (!string.IsNullOrWhiteSpace(title) && LooksLikeShowWindowTitle(title))
					{
						candidate = handle;
					}
				}
				catch
				{
				}
				return true;
			}, IntPtr.Zero);
			return candidate;
		}

		

		

		/// <summary>
		/// 标题是否带「放映窗口」特征。
		/// WPS 放映窗口实测标题：WPS Presentation Slide Show - [演示文稿1.pptx]
		/// Office 放映窗口实测标题：PowerPoint 幻灯片放映  -   演示文稿1
		/// 编辑窗口标题：演示文稿1.pptx - WPS 演示 / Microsoft PowerPoint - 演示文稿1
		/// </summary>
		private static bool LooksLikeShowWindowTitle(string title)
		{
			if (string.IsNullOrWhiteSpace(title))
			{
				return false;
			}
			string text = title.Trim();
			if (text.StartsWith("WPS Presentation Slide Show", StringComparison.OrdinalIgnoreCase) ||
				text.StartsWith("PowerPoint Slide Show", StringComparison.OrdinalIgnoreCase) ||
				text.IndexOf("Slide Show", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
			// 中文 / 其它语言：含「放映」「播放」关键字。
			return text.IndexOf("放映", StringComparison.Ordinal) >= 0 ||
				text.IndexOf("播放", StringComparison.Ordinal) >= 0;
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


		private bool TryWindowOnlyFallback(IntPtr hwnd)
		{
			if (hwnd == IntPtr.Zero)
			{
				// 窗口态自己找放映窗口：优先用本通道的 835 版标题匹配
				// （文件名 + 应用关键字，且唯一命中才采用），失败再退回公共检测。
				hwnd = FindShowWindowForWindowOnly();
			}
			if (hwnd == IntPtr.Zero || _windowOnlyShowing)
			{
				return false;
			}
			_hwnd = hwnd;
			_hadShowWindow = true;
			// 记录本场放映窗口：区分 Office / WPS 靠它的进程名，与标题语言无关。
			ProcessHelper.SetCurrentShowWindow(hwnd);
			if (!_windowOnlyShowing)
			{
				BeginWindowOnlyShow();
			}
			else
			{
				_lastActivity = DateTime.Now;
			}
			return true;
		}

		/// <summary>
		/// WPS ROT 空壳对象下的降级放映：只凭放映窗口显示工具栏，页数用占位值。
		/// 窗口消失时由 PollOnce 统一发 ShowEnd。
		/// </summary>
		private void BeginWindowOnlyShow()
		{
			// 窗口态没有 ROT 绑定流程，这里必须自己把版本信息标成对应软件；
			// 否则上一场 Office 放映留下的 IsOffice2016OrLater 会让翻页按钮停在底部。
			// 以本场放映窗口所属进程为准（进程名区分 Office/WPS）。
			string showPath = ProcessHelper.GetSlideShowProcessPathByWindow(_hwnd);
			if (!string.IsNullOrWhiteSpace(showPath))
			{
				Collection.PptVersionManager.UpdatePptApplicationInfo(showPath, string.Empty);
			}
			else
			{
				string wpsPath = ProcessHelper.GetWpsSlideShowProcessPath();
				if (!string.IsNullOrWhiteSpace(wpsPath))
				{
					Collection.PptVersionManager.UpdatePptApplicationInfo(wpsPath, string.Empty);
				}
			}
			_windowOnlyShowing = true;
			_pptFilePath = string.Empty;
			_slides = new List<Slide>();
			_slidesCount = 1;
			_currentPage = 1;
			// 走到窗口态兜底，只说明 COM 侧看不到放映窗口（SlideShowWindows.Count == 0），
			// Application / Presentation 往往还是可用的。把 Slides 集合与真实页数取出来：
			// ① ExportThumbnail 依赖 _slidesObject，不取就永远返回 false → 缩略图导不出；
			// ② 页数写死成 1 会让缩略图面板只建 1 项，即使后来拿到页数也重建不出更多。
			// 取不到时保持原来的占位值，不影响窗口态兜底本身。
			if (_presentation != null)
			{
				_slidesObject = GetProperty(_presentation, "Slides");
				int count = GetSlidesCount(_presentation);
				if (count > 0)
				{
					_slidesCount = count;
					_slides = LoadSlides(_presentation);
				}
			}
			_isShowing = true;
			_lastActivity = DateTime.Now;
			ShowBegin?.Invoke(this, EventArgs.Empty);
		}

		private void BeginShow()
		{
			// 【第一步：无条件重置页码为 1】必须放在所有缩略图/页数 COM 调用之前。
			// 上一版把 LoadSlides / InitPptAnalyzer 放在归 1 之前，COM 刚起来时这些
			// 逐页 COM 调用会抛异常，被 PollTick 的 TryCatchAction 吞掉 →
			// 归 1 与 ShowBegin 全都不执行（用户实测「改了缩略图后页码不重置」）。
			// 缩略图初始化失败绝不能影响页码重置与工具栏显示。
			_currentPage = 1;
			_pptFilePath = GetStringProperty(_presentation, "FullName");
			// 缩略图分析器的初始化是「有则更好」的事后步骤，单独兜异常：
			// 每场放映都重新导出（PPT 可能被编辑过），但失败不影响本场放映本身。
			try
			{
				if (!string.IsNullOrWhiteSpace(_pptFilePath))
				{
					PptAnalyzer.ResetForNewShow(_pptFilePath);
					PptAnalyzer.InitPptAnalyzer(_pptFilePath);
				}
			}
			catch (Exception ex)
			{
				Log.WriteDebug("RotPptDriver InitPptAnalyzer failed: " + ex.Message);
			}
			// 【第二步：清掉上一场的放映窗口引用】
			// 上一场的 _slideShowWindow 若残留，GetCurrentPage 读到的还是上一场页码，
			// 会把刚归的 1 覆盖掉（用户实测「显示还是上一次的值」）。
			// 【不能 SafeRelease】这些 RCW 与 Application 共享 COM 身份计数，
			// Release 会让引用计数归零，后续再访问报「COM 对象已分离」
			// （c341b14 历史教训：RCW 现取现用、不释放）。这里只清引用交给 GC，
			// 不动引用计数。清掉后本轮不再读页码（保持 1），
			// 等下一轮 PollOnce 重新绑到新场窗口后读到真实页码。
			_slideShowWindow = null;
			// 页数/Slides 列表同样可能因 COM 未就绪而失败，与页码初始化隔离。
			try
			{
				_slidesObject = GetProperty(_presentation, "Slides");
				int count = GetSlidesCount(_presentation);
				if (count > 0)
				{
					_slidesCount = count;
					_slides = LoadSlides(_presentation);
				}
			}
			catch (Exception ex)
			{
				Log.WriteDebug("RotPptDriver load slides in BeginShow failed: " + ex.Message);
			}
			_hwnd = ResolveShowWindowHandle();
			if (_hwnd != IntPtr.Zero)
			{
				// 记录本场放映窗口：区分 Office / WPS 靠它的进程名。
				ProcessHelper.SetCurrentShowWindow(_hwnd);
			}
			if (_slidesCount <= 0)
			{
				// 连页数都拿不到，说明这不是一场真正可用的放映，下个 tick 再试；
				// 但如果窗口检测确实看到了放映窗口，就退回窗口态显示工具栏
				//（页码用占位值），这是 835/836 就有的兜底能力。
				Log.WriteDebug("RotPptDriver BeginShow deferred: pages=" + _slidesCount);
				IntPtr fallbackHwnd = ProcessHelper.FindSlideShowWindow();
				if (fallbackHwnd != IntPtr.Zero)
				{
					TryWindowOnlyFallback(fallbackHwnd);
				}
				return;
			}
			// 只要确认在放映（页数有效）就发 ShowBegin 让工具栏出现，不再以 HWND 为硬门槛。
			// 用户本机 COM/ROT 都可能拿不到放映窗口句柄；此前 HWND=0 时直接 return，
			// 导致工具栏永远不显示、也没法翻页。工具栏的置顶由 Owner 关系维持，HWND 只用于
			// 焦点交还和定位，缺失时后续 tick 会在 ResolveShowWindowHandle 里继续补。
			if (_hwnd == IntPtr.Zero)
			{
				Log.WriteDebug("RotPptDriver ShowBegin without HWND (will keep resolving).");
			}
			_isShowing = true;
			_lastActivity = DateTime.Now;
			ShowBegin?.Invoke(this, EventArgs.Empty);
			Log.WriteDebug("RotPptDriver ShowBegin pages=" + _slidesCount + " hwnd=" + _hwnd);
		}

		private void RaiseShowEndIfNeeded()
		{
			if (!_isShowing)
			{
				return;
			}
			_isShowing = false;
			_currentPage = 0;
			_hwnd = IntPtr.Zero;
			ProcessHelper.ClearCurrentShowProcessPath();
			ShowEnd?.Invoke(this, EventArgs.Empty);
			Log.WriteDebug("RotPptDriver ShowEnd");
		}

		private void TryBindBestApplication()
		{
			BindRank bestRank;
			BindRank boundRank;
			object best = FindBestApplication(out bestRank, out boundRank);
			if (best == null)
			{
				return;
			}

			if (_app != null)
			{
				if (AreSameComObject(best, _app))
				{
					SafeRelease(best);
					_needRebind = false;
					return;
				}
				// 绑定对象相同优先级但 ROT 包装不同：保留旧绑定，避免无谓重建。
				if (bestRank <= boundRank && IsCurrentPresentationReadable())
				{
					SafeRelease(best);
					_needRebind = false;
					return;
				}
				RaiseShowEndIfNeeded();
				ReleaseBinding(false);
			}

			_app = best;
			_presentation = GetProperty(_app, "ActivePresentation");
			_needRebind = false;

			// 翻页按钮的默认布局取决于版本管理器里的 IsOffice2016OrLater（Office 2016+ 底部，
			// 其余两侧）。COM 通道绑定时会更新它，本通道也要更新，否则 Office 会错落到两侧。
			string appPath = GetStringProperty(_app, "Path");
			string appVersion = GetStringProperty(_app, "Version");
			if (!string.IsNullOrWhiteSpace(appPath))
			{
				Collection.PptVersionManager.UpdatePptApplicationInfo(appPath, appVersion);
			}
			Log.WriteDebug("RotPptDriver bound application, rank=" + bestRank);
		}

		private bool IsCurrentPresentationReadable()
		{
			try
			{
				return _presentation != null && GetStringProperty(_presentation, "FullName").Length > 0;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// 枚举 ROT，挑优先级最高的演示程序对象：有演示文稿=1，有放映窗口=2，
		/// 放映窗口处于活动/前台=3。多开时按当前演示文稿区分，优先级低者不抢占。
		/// </summary>
		private object FindBestApplication(out BindRank bestRank, out BindRank boundRank)
		{
			bestRank = BindRank.Unusable;
			boundRank = BindRank.Unusable;
			IRunningObjectTable table = null;
			IEnumMoniker enumerator = null;
			object best = null;
			bool bestIsPreferred = false;
			List<object> scanned = new List<object>();
			HashSet<string> appMonikers = BuildApplicationMonikers();

			try
			{
				if (GetRunningObjectTable(0, out table) != 0 || table == null)
				{
					return null;
				}
				table.EnumRunning(out enumerator);
				if (enumerator == null)
				{
					return null;
				}

				IMoniker[] batch = new IMoniker[1];
				IntPtr fetched = IntPtr.Zero;
				while (enumerator.Next(1, batch, fetched) == 0 && batch[0] != null)
				{
					IBindCtx context = null;
					object comObject = null;
					object candidate = null;
					bool ownedByList = false;
					string displayName = string.Empty;

					try
					{
						CreateBindCtx(0, out context);
						batch[0].GetDisplayName(context, null, out displayName);

						bool isApplication = appMonikers.Contains(displayName) ||
							KnownAppClsids.Contains(displayName);
						bool isPresentation = IsPresentationMoniker(displayName);
						if (!isApplication && !isPresentation)
						{
							continue;
						}

						table.GetObject(batch[0], out comObject);
						if (comObject == null)
						{
							continue;
						}

						if (isApplication)
						{
							candidate = comObject;
							comObject = null;
						}
						else
						{
							candidate = GetProperty(comObject, "Application");
						}
						if (candidate == null)
						{
							continue;
						}

						bool duplicate = false;
						foreach (object seen in scanned)
						{
							if (AreSameComObject(seen, candidate))
							{
								duplicate = true;
								break;
							}
						}
						if (duplicate)
						{
							continue;
						}
						scanned.Add(candidate);
						ownedByList = true;

						BindRank rank = RankApplication(candidate);
						if (_app != null && AreSameComObject(candidate, _app))
						{
							boundRank = rank;
						}
						// 同分时优先选「新接口」moniker（{44720441-…A48}）。
						// 实测：新版 WPS 会同时注册新旧两个 moniker，两者指向同一个 wpp.exe，
						// 但**旧接口取到的 Slide 对象没有 Export 方法**（DISP_E_UNKNOWNNAME），
						// 用它导出缩略图必然失败。EnumRunning 的枚举顺序不保证新旧顺序，
						// 所以这里显式让新接口胜出。老版本 WPS 只有旧接口，仍然可用。
						bool preferNew = IsPreferredAppMoniker(displayName);
						if (rank > bestRank || (rank == bestRank && preferNew && !bestIsPreferred))
						{
							SafeRelease(best);
							best = candidate;
							candidate = null;
							bestRank = rank;
							bestIsPreferred = preferNew;
						}
					}
					catch (Exception ex)
					{
						Log.WriteDebug("RotPptDriver ROT entry skipped: " + ex.Message);
					}
					finally
					{
						if (!ownedByList)
						{
							SafeRelease(candidate);
						}
						SafeRelease(comObject);
						SafeRelease(context);
						SafeRelease(batch[0]);
					}
				}
			}
			catch (Exception ex)
			{
				Log.WriteError("RotPptDriver ROT scan failed: " + ex.Message);
			}
			finally
			{
				foreach (object seen in scanned)
				{
					if (!ReferenceEquals(seen, best))
					{
						SafeRelease(seen);
					}
				}
				scanned.Clear();
				SafeRelease(enumerator);
				SafeRelease(table);
			}
			return best;
		}

		private static HashSet<string> BuildApplicationMonikers()
		{
			HashSet<string> monikers = new HashSet<string>(KnownAppClsids, StringComparer.OrdinalIgnoreCase);
			foreach (string automationId in AutomationIds)
			{
				Guid clsid;
				if (CLSIDFromProgID(automationId, out clsid) == 0 && clsid != Guid.Empty)
				{
					monikers.Add("!" + clsid.ToString("B").ToUpperInvariant());
				}
			}
			return monikers;
		}

		/// <summary>
		/// 是否是「优先使用」的演示程序 moniker。
		/// 新版 WPS 的 {44720441-…A48}（新接口）优先于 {44720441-…A47}（旧接口）：
		/// 两者指向同一个 wpp.exe，但旧接口取到的 Slide 对象没有 Export 方法，
		/// 用它导出缩略图会抛 DISP_E_UNKNOWNNAME。
		/// </summary>
		private static bool IsPreferredAppMoniker(string displayName)
		{
			if (string.IsNullOrEmpty(displayName))
			{
				return false;
			}
			return displayName.IndexOf("{44720441-94BF-4940-926D-4F38FECF2A48}",
				StringComparison.OrdinalIgnoreCase) >= 0;
		}

		private static bool IsPresentationMoniker(string displayName)
		{
			if (string.IsNullOrEmpty(displayName))
			{
				return false;
			}
			string lower = displayName.ToLowerInvariant();
			foreach (string suffix in SlideDocumentSuffixes)
			{
				if (lower.Contains(suffix))
				{
					return true;
				}
			}
			return false;
		}

		private BindRank RankApplication(object application)
		{
			if (application == null)
			{
				return BindRank.Unusable;
			}
			object presentation = GetProperty(application, "ActivePresentation");
			if (presentation == null)
			{
				return BindRank.Unusable;
			}
			try
			{
				object window = GetProperty(presentation, "SlideShowWindow");
				if (window != null)
				{
					try
					{
						object active = GetProperty(window, "Active");
						if (IsTriStateTrue(active) || IsWindowOnForeground(window))
						{
							return BindRank.ShowWindowActive;
						}
					}
					finally
					{
						SafeRelease(window);
					}
					return BindRank.ShowWindowOpen;
				}

				// 部分 WPS 版本不返回 SlideShowWindow 的属性，但 SlideShowWindows 有计数。
				object windows = GetProperty(application, "SlideShowWindows");
				try
				{
					int count = Convert.ToInt32(GetProperty(windows, "Count"), CultureInfo.InvariantCulture);
					return count > 0 ? BindRank.ShowWindowOpen : BindRank.HasDocument;
				}
				catch
				{
					return BindRank.HasDocument;
				}
				finally
				{
					SafeRelease(windows);
				}
			}
			catch
			{
				return BindRank.HasDocument;
			}
			finally
			{
				SafeRelease(presentation);
			}
		}

		private static bool IsTriStateTrue(object value)
		{
			if (value == null)
			{
				return false;
			}
			if (value is bool)
			{
				return (bool)value;
			}
			try
			{
				return Convert.ToInt32(value, CultureInfo.InvariantCulture) == -1;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// 判断两个进程是否属于同一套 WPS 演示产品。WPS 的主程序与放映进程是分开的，
		/// 非全屏放映时前台焦点落在主程序上，需要把它们视为同一个应用。
		/// </summary>
		private static bool SameWpsSuite(string first, string second)
		{
			bool firstMain = first.StartsWith("wps", StringComparison.Ordinal);
			bool firstShow = first.StartsWith("wpp", StringComparison.Ordinal);
			bool secondMain = second.StartsWith("wps", StringComparison.Ordinal);
			bool secondShow = second.StartsWith("wpp", StringComparison.Ordinal);
			return (firstMain && secondShow) || (firstShow && secondMain);
		}

		/// <summary>
		/// 前台窗口是否属于这场放映：同进程直接成立；WPS 则放宽到同套产品进程。
		/// </summary>
		private static bool IsWindowOnForeground(object window)
		{
			IntPtr hwnd = ReadWindowHandle(window);
			if (hwnd == IntPtr.Zero)
			{
				return false;
			}
			IntPtr foreground = GetForegroundWindow();
			if (foreground == IntPtr.Zero)
			{
				return false;
			}
			uint foregroundPid;
			uint windowPid;
			GetWindowThreadProcessId(foreground, out foregroundPid);
			GetWindowThreadProcessId(hwnd, out windowPid);
			if (foregroundPid == 0 || windowPid == 0)
			{
				return false;
			}
			if (foregroundPid == windowPid)
			{
				return true;
			}
			try
			{
				using (Process front = Process.GetProcessById((int)foregroundPid))
				using (Process owner = Process.GetProcessById((int)windowPid))
				{
					return SameWpsSuite(front.ProcessName.ToLowerInvariant(),
						owner.ProcessName.ToLowerInvariant());
				}
			}
			catch
			{
				return false;
			}
		}

		private static int GetSlideShowWindowCount(object application)
		{
			object windows = GetProperty(application, "SlideShowWindows");
			try
			{
				return Convert.ToInt32(GetProperty(windows, "Count"), CultureInfo.InvariantCulture);
			}
			catch
			{
				return 0;
			}
			finally
			{
				SafeRelease(windows);
			}
		}

		private static int GetSlidesCount(object presentation)
		{
			object slides = GetProperty(presentation, "Slides");
			try
			{
				return Convert.ToInt32(GetProperty(slides, "Count"), CultureInfo.InvariantCulture);
			}
			catch
			{
				return 0;
			}
			finally
			{
				SafeRelease(slides);
			}
		}

		private static int GetCurrentPage(object window)
		{
			if (window == null)
			{
				return 0;
			}
			object view = GetProperty(window, "View");
			object slide = null;
			try
			{
				slide = GetProperty(view, "Slide");
				return Convert.ToInt32(GetProperty(slide, "SlideIndex"), CultureInfo.InvariantCulture);
			}
			catch
			{
				return 0;
			}
			finally
			{
				SafeRelease(slide);
				SafeRelease(view);
			}
		}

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
				int count = Convert.ToInt32(GetProperty(slides, "Count"), CultureInfo.InvariantCulture);
				// 不依赖 as Slides 早期绑定：ROT 取到的集合在混装环境强转会失败，
				// 用 1 基索引逐个取 Item，再转成 Slide 供缩略图导出使用。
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
			catch (Exception ex)
			{
				Log.WriteDebug("RotPptDriver load slides failed: " + ex.Message);
			}
			finally
			{
				SafeRelease(slides);
			}
			return result;
		}

		/// <summary>
		/// 取带索引的 COM 属性（如 Slides.Item(index)、SlideShowWindows.Item(1)）。
		/// Item 是**带索引的属性**，必须用 BindingFlags.InvokeMethod 调用；
		/// 用 GetProperty + 索引参数在本机 Office 上会抛 DISP_E_MEMBERNOTFOUND，
		/// 被 catch 吞掉后返回 null → 放映窗口取不到、
		/// 页码读不出、翻页/结束放映全部失效。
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


		private IntPtr ResolveShowWindowHandle()
		{
			IntPtr hwnd = ReadWindowHandle(_slideShowWindow);
			if (hwnd != IntPtr.Zero)
			{
				return hwnd;
			}
			// COM 的 HWND 取不到时，用本通道自带的查找。
			// 这里不能继续用 835 版的 FindWindowByTitle：它在 WPS 下必然「有歧义」——
			// 编辑窗口（演示文稿1.pptx - WPS 演示）和放映窗口
			// （WPS Presentation Slide Show - [演示文稿1.pptx]）都含文件名与「WPS」，
			// 于是返回 0，放映时连放映窗口都绑不上。
			// 自有查找要求标题带「放映特征」，编辑窗口被排除，放映窗口能命中。
			return FindShowWindowForWindowOnly();
		}

		private static IntPtr ReadWindowHandle(object window)
		{
			if (window == null)
			{
				return IntPtr.Zero;
			}
			try
			{
				SlideShowWindow typed = (SlideShowWindow)window;
				return new IntPtr(typed.HWND);
			}
			catch
			{
				return IntPtr.Zero;
			}
		}


		public void NextPage()
		{
			if (TryWindowOnlyKey(0x27)) // VK_RIGHT
			{
				return;
			}
			InvokeView("Next");
		}

		public void PreviousPage()
		{
			if (TryWindowOnlyKey(0x25)) // VK_LEFT
			{
				return;
			}
			InvokeView("Previous");
		}

		private bool TryWindowOnlyKey(uint virtualKey)
		{
			if (!_windowOnlyShowing || _hwnd == IntPtr.Zero)
			{
				return false;
			}
			WindowsApi.PostMessage(_hwnd, 0x0100, virtualKey, 0); // WM_KEYDOWN
			WindowsApi.PostMessage(_hwnd, 0x0101, virtualKey, 0); // WM_KEYUP
			return true;
		}

		public void Exit()
		{
			if (TryWindowOnlyKey(0x1B)) // VK_ESCAPE
			{
				return;
			}
			InvokeView("Exit");
		}

		public void GotoSlide(int index)
		{
			object view = GetProperty(_slideShowWindow, "View");
			try
			{
				view.GetType().InvokeMember("GotoSlide", BindingFlags.InvokeMethod, null, view,
					new object[] { index, (int)MsoTriState.msoFalse });
			}
			catch (Exception ex)
			{
				Log.WriteDebug("RotPptDriver GotoSlide failed: " + ex.Message);
			}
			finally
			{
				SafeRelease(view);
			}
		}

		public void SetPointerColor(int color)
		{
			PointerType = PpSlideShowPointerType.ppSlideShowPointerPen;
			object view = GetProperty(_slideShowWindow, "View");
			try
			{
				object pointerColor = GetProperty(view, "PointerColor");
				try
				{
					SetProperty(pointerColor, "RGB", color);
				}
				finally
				{
					SafeRelease(pointerColor);
				}
			}
			catch (Exception ex)
			{
				Log.WriteDebug("RotPptDriver SetPointerColor failed: " + ex.Message);
			}
			finally
			{
				SafeRelease(view);
			}
		}

		public void UpdatePointerColor()
		{
			object view = GetProperty(_slideShowWindow, "View");
			object pointerColor = null;
			try
			{
				pointerColor = GetProperty(view, "PointerColor");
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
			finally
			{
				SafeRelease(pointerColor);
				SafeRelease(view);
			}
		}

		public void ResetPointerColor()
		{
			Color color = PenSettings.DefaultColor;
			PointerColor = color;
			// 本方法由 ShowEnd 调用，此时放映已结束、_slideShowWindow 可能已失效；
			// SetPointerColor 会强制把指针切成画笔并访问放映窗口，既弄乱鼠标态又
			// 产生无谓的 COM 异常。放映已结束时只复位缓存值，下次放映重新读取。
			if (!IsShowing || _slideShowWindow == null)
			{
				return;
			}
			SetPointerColor((color.B << 16) | (color.G << 8) | color.R);
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			// 兼容调用通道不参与 /debug 模拟放映。
		}

		public void ResetPageState()
		{
			_slidesCount = 1;
			_currentPage = 1;
		}

		/// <summary>
		/// 用后期绑定从缓存的 Slides 集合取指定页并导出 JPG。ROT 对象无法转成
		/// 早期绑定 Slide 接口，Export 必须直接对 COM 对象调用。
		/// </summary>
		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			if (_slidesObject == null)
			{
				return false;
			}
			object slide = null;
			try
			{
				slide = GetIndexedProperty(_slidesObject, "Item", slideIndex);
				if (slide == null)
				{
					// WPS 的集合接受具名 "Item"，但 Office 的 Slides 后期绑定有时
					// 只认默认成员（匿名索引器）。再试一次默认成员取页。
					slide = GetIndexedProperty(_slidesObject, "", slideIndex);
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
				Log.WriteDebug("RotPptDriver export thumbnail failed at " + slideIndex + ": " + ex.Message);
				return false;
			}
			finally
			{
				SafeRelease(slide);
			}
		}

		private void InvokeView(string methodName)
		{
			object view = GetProperty(_slideShowWindow, "View");
			try
			{
				view.GetType().InvokeMember(methodName, BindingFlags.InvokeMethod, null, view, null);
			}
			catch (Exception ex)
			{
				if (IsBusyException(ex))
				{
					System.Threading.Thread.Sleep(BusyRetryDelayMs);
				}
				Log.WriteDebug("RotPptDriver " + methodName + " failed: " + ex.Message);
			}
			finally
			{
				SafeRelease(view);
			}
		}

		private static bool IsBusyException(Exception ex)
		{
			Exception current = ex;
			while (current != null)
			{
				if (SyntacticSugar.IsTransientComException(current))
				{
					return true;
				}
				current = current.InnerException;
			}
			return false;
		}

		private void ReleaseBinding(bool final)
		{
			if (final)
			{
				SafeFinalRelease(_slideShowWindow);
				SafeFinalRelease(_presentation);
				SafeFinalRelease(_app);
			}
			else
			{
				SafeRelease(_slideShowWindow);
				SafeRelease(_presentation);
				SafeRelease(_app);
			}
			_slideShowWindow = null;
			_presentation = null;
			_app = null;
			SafeRelease(_slidesObject);
			_slidesObject = null;
			_slides = new List<Slide>();
			_hwnd = IntPtr.Zero;
			_slidesCount = 0;
			_currentPage = 0;
			_hadShowWindow = false;
			_lastActivity = DateTime.MinValue;

			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
		}

		private static object SafeReplace(object oldValue, object newValue)
		{
			SafeRelease(oldValue);
			return newValue;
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

		private static void SetProperty(object target, string name, object value)
		{
			if (target == null)
			{
				return;
			}
			target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, new[] { value });
		}

		private static string GetStringProperty(object target, string name)
		{
			object value = GetProperty(target, name);
			return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
		}

		/// <summary>
		/// 比较两个 COM 包装是否指向同一个底层对象。取各自的规范 IUnknown 指针值比较，
		/// 指针用完立即释放，避免 RCW 引用计数泄漏导致演示程序进程残留。
		/// </summary>
		private static bool AreSameComObject(object left, object right)
		{
			if (ReferenceEquals(left, right))
			{
				return true;
			}
			if (left == null || right == null)
			{
				return false;
			}
			return IdentityOf(left) == IdentityOf(right);
		}

		private static long IdentityOf(object comObject)
		{
			IntPtr unknown = IntPtr.Zero;
			try
			{
				unknown = Marshal.GetIUnknownForObject(comObject);
				return unknown.ToInt64();
			}
			catch
			{
				return 0L;
			}
			finally
			{
				if (unknown != IntPtr.Zero)
				{
					Marshal.Release(unknown);
				}
			}
		}

		private static void SafeRelease(object value)
		{
			if (value == null || !Marshal.IsComObject(value))
			{
				return;
			}
			try
			{
				Marshal.ReleaseComObject(value);
			}
			catch
			{
				// 对象已被释放时忽略。
			}
		}

		private static void SafeFinalRelease(object value)
		{
			if (value == null || !Marshal.IsComObject(value))
			{
				return;
			}
			try
			{
				Marshal.FinalReleaseComObject(value);
			}
			catch
			{
				// 对象已被释放时忽略。
			}
		}

		private delegate bool WindowEnumerator(IntPtr handle, IntPtr parameter);

		[DllImport("ole32.dll")]
		private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);

		[DllImport("ole32.dll")]
		private static extern int CreateBindCtx(int reserved, out IBindCtx context);

		[DllImport("ole32.dll", CharSet = CharSet.Unicode)]
		private static extern int CLSIDFromProgID(string progId, out Guid clsid);

		[DllImport("user32.dll")]
		private static extern IntPtr GetForegroundWindow();

		[DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool EnumWindows(WindowEnumerator callback, IntPtr parameter);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool IsWindowVisible(IntPtr handle);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetWindowTextLength(IntPtr handle);

	}
}
