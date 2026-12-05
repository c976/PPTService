using System.Text;
using System.IO;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// 窗口事件检测通道：用 WinEvent 钩子感知放映窗口出现/消失/前台变化，
	/// 用低层键盘钩子识别放映中的前后翻页，并用定时器兜底检查进程退出。
	/// 显示/隐藏不依赖 COM；命中放映窗口后用自带 COM 读取真实页码，读不到仍用 1/1 兜底。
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

		// WinEvent 自带一套 COM 后期绑定读取页码，不复用 COMPlus/ROT 驱动状态。
		// ProgID 与 CLSID 与 ClassroomAnnotation 的 Office.cs 保持一致：
		//   WPS  → KWPP.Application / CLSID {44720441-...-A48}
		//   Office → PowerPoint.Application
		private static readonly string[] SlideProgIds =
		{
			"KWPP.Application", "PowerPoint.Application"
		};

		private static readonly string[] SlideClsids =
		{
			"44720441-94BF-4940-926D-4F38FECF2A48",
			"91493441-5A91-11CF-8700-00AA0060263B"
		};

		private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd,
			int idObject, int idChild, uint eventThread, uint eventTime);

		private delegate IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam);

		private readonly List<IntPtr> _winEventHooks = new List<IntPtr>();
		private IntPtr _keyboardHook;
		private WinEventProc _winEventProc;
		private KeyboardProc _keyboardProc;

		// 缓存已绑定的 Application / Presentation。
		//
		// 之前每轮轮询都重新 Marshal.GetActiveObject + 重新匹配放映窗口，
		// 一轮下来 20~25 次后期绑定 COM 调用，且全部跑在 UI 线程（DispatcherTimer），
		// 放映时 Office 疯狂创建/销毁窗口又会触发 WinEvent 钩子无节流地再排一次轮询
		// ——形成正反馈，WPF 消息循环被饿死，表现为「只有 WinEvent 通道卡顿」。
		//
		// 缓存后每轮只需读页码（2~3 次调用），绑定只在放映窗口变化或对象失效时重做。
		private object _cachedApp;
		private object _cachedPresentation;
		private IntPtr _cachedShowHwnd;

		// 本轮 COM 实读到的页码（读不到就是 0）。
		// 与 _currentPage 分开：_currentPage 在读取失败时会保留上一场的旧页码，
		// 新一轮放映若直接用它，工具栏会先显示上一场的页码（如 37），
		// 等 2~3 秒 COM 通了才跳回真实页码。基类靠这个字段判断「本轮读到了没有」。
		private int _pageThisRound;

		// 本场放映是否已初始化过缩略图分析器。
		// 每轮轮询都会重绑 COM，若每轮都调 InitPptAnalyzer 会反复重置
		// 「已分析页」缓存字典，导致缩略图反复重导、面板只见占位图。
		private bool _analyzerInitialized;

		/// <summary>记下本轮绑定到的对象，供后续轮询与缩略图导出复用。</summary>
		private void CacheBinding(IntPtr showHwnd, object app, object presentation)
		{
			_cachedApp = app;
			_cachedPresentation = presentation;
			_cachedShowHwnd = showHwnd;
		}

		/// <summary>清掉缓存的绑定（放映窗口变了或对象已失效）。</summary>
		private void ClearCache()
		{
			// 不 Release 这些 RCW：它们与 Application 共享 COM 身份计数，
			// 提前释放会让后续访问报「COM 对象已分离」。只清引用，由 GC 回收。
			_cachedApp = null;
			_cachedPresentation = null;
			_cachedShowHwnd = IntPtr.Zero;
			// 放映窗口失效 = 这一场结束了：下一场要按新的演示文稿重新初始化
			// 缩略图分析器，否则会沿用上一场的缓存目录与页索引。
			_analyzerInitialized = false;
		}

		protected override IntPtr FindShowWindow()
		{
			// 本通道自建查找，参照 ROT 通道：只认「放映特征标题」，且要求窗口
			// 属于演示程序进程（powerpnt / wpp / wps）。
			//
			// 为什么不用公共的 ProcessHelper.FindSlideShowWindow()：
			// 它的「全屏」判据是「接近占满显示器 + 有 Owner 或标题为空」，
			// **最大化**的编辑窗口同样满足（最大化后接近占满屏幕、且带 Owner），
			// 于是编辑窗口被当成放映窗口 → 工具栏绑到编辑窗口上、层级错乱。
			// 放映窗口与编辑窗口的真正区别在标题：编辑窗口标题是
			// 「演示文稿1.pptx - WPS 演示」，不含任何放映特征，天然被排除。
			IntPtr hwnd = FindShowWindowByShowTitle();
			if (hwnd == IntPtr.Zero)
			{
				// 第二级：标题同时含「放映特征」与本场演示文稿文件名（ROT 通道同思路）。
				hwnd = FindShowWindowByShowTitleAndFile(CurrentFileName());
			}
			if (hwnd != IntPtr.Zero)
			{
				int page;
				int total;
				if (TryReadSlideInfoFromCom(hwnd, out page, out total))
				{
					ApplyComSlideInfo(page, total);
				}
			}
			return hwnd;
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
		///
		/// 只在**能确证**是外部进程时才排除：进程名读不出来（权限不足等）
		/// 时一律放行，避免真实放映窗口被误杀。标题判据本身已经很严，
		/// 这一层只用来挡掉「播放」这种常见词命中的无关软件窗口。
		/// </summary>
		private static bool IsPresentationProcessWindow(IntPtr handle)
		{
			string processName = ProcessHelper.GetProcessNameByWindow(handle);
			if (string.IsNullOrWhiteSpace(processName))
			{
				// 取不到进程名：不做硬排除。
				return true;
			}
			return ProcessHelper.IsOfficeProcessName(processName) ||
				ProcessHelper.IsWpsProcessName(processName);
		}

		/// <summary>当前绑定的演示文稿文件名（不含路径）；取不到时返回空串。</summary>
		private string CurrentFileName()
		{
			try
			{
				string full = GetStringProperty(_cachedPresentation, "FullName");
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

		/// <summary>标题是否带「放映窗口」特征。</summary>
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
			// 钩子是**系统范围**的（idProcess=0, idThread=0），放映时 Office 会
			// 疯狂创建/销毁窗口，钩子回调密度极高。
			//
			// 旧写法每次钩子都 Dispatcher.BeginInvoke(PollOnce)，而 PollOnce 一轮要
			// 20~25 次后期绑定 COM 调用且全部跑在 UI 线程 —— 于是形成正反馈：
			//   COM 调用 → 触发窗口创建/销毁 → 钩子 → 再排一次全量 COM 轮询 → …
			// WPF 消息循环被饿死，表现为「只有 WinEvent 通道卡顿，
			// 工具栏与设置窗口无响应」，而 COM / COM增强 / ROT 都不卡。
			//
			// 现在钩子什么都不做：轮询本来就由基类的 300ms 定时器无条件驱动
			//（见 WindowPptDriverBase.OnStart），钩子只是额外的加速手段，
			// 不是必需路径。去掉它就把「事件频率」与「COM 频率」彻底解耦。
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

		/// <summary>
		/// 本场放映的演示文稿路径。
		/// 基类原本返回空串 → 缩略图目录、分享用的文件名都拿不到。
		/// </summary>
		public override string PptFilePath
		{
			get
			{
				try
				{
					string full = GetStringProperty(_cachedPresentation, "FullName");
					return string.IsNullOrWhiteSpace(full) ? string.Empty : full;
				}
				catch
				{
					return string.Empty;
				}
			}
		}

		/// <summary>
		/// 取本轮放映的当前页码。
		///
		/// 用 _pageThisRound（本轮 COM 实读值）而不是 _currentPage：
		/// 后者在读取失败时会保留上一场的旧页码，正是「新一轮先显示上一场页码」的来源。
		/// 读不到时返回 false，由基类保持占位值 1。
		/// </summary>
		protected override bool TryGetCurrentPage(out int page)
		{
			page = _pageThisRound;
			return page > 0;
		}

		/// <summary>
		/// 取出本场放映的强类型 Slide 列表。
		///
		/// 参照 ROT 通道的 LoadSlides：不依赖 as Slides 早期绑定，
		/// 用 1 基索引逐个取 Item，再转成 Slide 供缩略图导出的兜底路径使用。
		/// 转不动的项直接跳过。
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
				}
			}
			catch
			{
				// 取不到就返回已取到的部分，不影响其它功能。
			}
			return result;
		}

		private bool TryReadSlideInfoFromCom(IntPtr expectedHwnd, out int page, out int total)
		{
			page = 0;
			total = 0;
			// 本轮实读值：读不到就是 0，供基类判断「这一轮有没有读到页码」。
			_pageThisRound = 0;
			object app = null;
			object presentation = null;
			// 优先复用缓存的 Application：Marshal.GetActiveObject 在 Office 下要遍历 ROT
			// 并跨 apartment 封送，是整个流程里最贵的单步。只有放映窗口变了、
			// 或缓存对象失效时才重新绑定。
			if (_cachedApp != null && _cachedShowHwnd == expectedHwnd)
			{
				app = _cachedApp;
				presentation = _cachedPresentation;
			}
			else
			{
				// 按放映窗口所属软件挑 Application：Office/WPS 同时打开时，
				// 固定顺序试 ProgID 会绑到另一个软件，读出错误的页码/页数。
				if (!BindSlideApplication(expectedHwnd, out app, out presentation))
				{
					return false;
				}
			}
			object window = null;
			object view = null;
			object slide = null;
			object slides = null;
			try
			{
				window = MatchSlideWindow(app, expectedHwnd);
				if (window == null)
				{
					// 匹配不上说明绑定已失效，下轮重新绑定。
					ClearCache();
					return false;
				}
				// 记下绑定到的放映窗口，供缩略图导出复用（不必重新绑定）。
				CacheBinding(expectedHwnd, app, presentation);
				view = GetProperty(window, "View");
				slide = GetProperty(view, "Slide");
				page = ToInt(GetProperty(slide, "SlideIndex"));
				if (page == 0)
				{
					page = ToInt(GetProperty(view, "CurrentShowPosition"));
				}
				_pageThisRound = page;
				// 总页数：优先用放映窗口自己的 Presentation（空壳 Application 拿不到），
				// 退而用绑定的 Application 的 ActivePresentation，
				// 再退而用窗口的 Presentation 的 Slides。
				object windowPresentation = GetProperty(window, "Presentation");
				if (windowPresentation != null)
				{
					slides = GetProperty(windowPresentation, "Slides");
					total = ToInt(GetProperty(slides, "Count"));
					// 填充强类型 Slide 列表：缩略图导出失败时的兜底路径要用
					// （基类的 Slides 之前一直是空列表，兜底路径永远走不通）。
					_slides.Clear();
					_slides.AddRange(LoadSlides(windowPresentation));
					// 初始化缩略图分析器：设置缩略图保存目录并初始化「已分析页」字典。
					// 与 ROT 通道的 BeginShow 保持一致 —— 之前只有 ROT 与 COM 通道调过，
					// 本通道漏掉 → ThumbnailFilePath 为空 / 缓存字典是别的演示文稿的，
					// ExportOneThumbnail 无处可写、导出的页也不被记录，
					// 表现为「本通道缩略图出不来，ROT 正常」。
					// 只在首次绑定时做一次：每轮轮询都调会反复重置缓存字典。
					if (!_analyzerInitialized)
					{
						string filePath = GetStringProperty(windowPresentation, "FullName");
						if (!string.IsNullOrWhiteSpace(filePath))
						{
							PptAnalyzer.InitPptAnalyzer(filePath);
							_analyzerInitialized = true;
						}
					}
				}
				if (total <= 0 && presentation != null)
				{
					slides = GetProperty(presentation, "Slides");
					total = ToInt(GetProperty(slides, "Count"));
				}
				if (total <= 0)
				{
					// 再退一步：直接从放映窗口对象取 Slides。
					slides = GetProperty(window, "Slides");
					total = ToInt(GetProperty(slides, "Count"));
				}
				// 只要页码取到就算成功。
				// 原来要求 page > 0 && total > 0，总页数取不到时会把**页码一起丢掉**，
				// ApplyComSlideInfo 根本不被调用 → 缩略图页码一直停在 1/1，
				// 表现为「页码读出来了但缩略图页码有概率还是只有一页」。
				// ApplyComSlideInfo 内部对 total > 0 才更新总页数，两者本就独立。
				return page > 0;
			}
			catch (Exception ex)
			{
				// COM 读取失败（放映窗口已销毁、对象已分离等）不能往上抛：
				// 异常会冒到 PollOnceCore，导致本轮轮询整体中断、
				// _isShowing 永远置不上 → 工具栏不显示、也没有任何降级机会。
				Log.WriteDebug("WinEvent read slide info failed: " + ex.Message);
				page = 0;
				total = 0;
				return false;
			}
			finally
			{
				// 这里刻意不 Release 任何 RCW：
				// window/view/slide/slides/app/presentation 都是通过 Application
				// 反射取出的，与 Application 的 RCW 共享 COM 身份计数。
				// 提前 Release 会让后续再取同一对象报"COM 对象已分离"，
				// 表现为放映窗口取不到、页码读不出、工具栏不显示。
				// 交由 GC 回收即可。
			}
		}

		/// <summary>
		/// 缩略图导出：走 Presentation.Slides 集合的**后期绑定** Export。
		///
		/// 与 ROT / COM增强 一致：不用强类型 Slide（早期绑定强转在 WPS 下会失败，
		/// 集合会空），用 InvokeMember("Export") 在 Office 与 WPS 下都能导出。
		/// </summary>
		public override bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			object presentation = _cachedPresentation;
			if (presentation == null)
			{
				// 还没绑定成功（轮询尚未跑过）：临时绑一次。
				object app;
				object tempPresentation;
				if (!BindSlideApplication(_hwnd, out app, out tempPresentation))
				{
					return false;
				}
				presentation = tempPresentation;
			}
			object slidesObject = null;
			object slide = null;
			try
			{
				slidesObject = GetProperty(presentation, "Slides");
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
				Log.WriteDebug("WinEvent export thumbnail failed at " + slideIndex + ": " + ex.Message);
				return false;
			}
			finally
			{
				// 不 Release：与 Application 的 RCW 共享 COM 身份计数，交由 GC 回收。
				slide = null;
				slidesObject = null;
			}
		}

		/// <summary>
		/// 跳到指定页（缩略图面板点页码用）。
		/// 走 COM 的 View.GotoSlide(index, msoFalse)——合成键做不到定点跳页，
		/// 参照 ClassroomAnnotation 的 Office.Change：控制一律交给演示程序的 View 接口。
		/// </summary>
		public override void GotoSlide(int index)
		{
			int target = Math.Max(1, index);
			object app;
			object presentation;
			if (BindSlideApplication(_hwnd, out app, out presentation))
			{
				object window = null;
				object view = null;
				try
				{
					window = MatchSlideWindow(app, _hwnd);
					if (window != null)
					{
						view = GetProperty(window, "View");
						if (view != null)
						{
							// GotoSlide(int index, MsoTriState Anchor)
							view.GetType().InvokeMember("GotoSlide", BindingFlags.InvokeMethod, null, view,
								new object[] { target, 0 });
							_currentPage = target;
							return;
						}
					}
				}
				catch (Exception ex)
				{
					Log.WriteDebug("WinEvent GotoSlide failed: " + ex.Message);
				}
				finally
				{
				}
			}
			base.GotoSlide(target);
		}

		/// <summary>
		/// 通过 COM 控制放映：拿 View 后调 Next / Previous / Exit。
		/// 与 ClassroomAnnotation 同思路——窗口只负责判定「在不在放映」，
		/// 翻页/退出交给演示程序自己的 COM 接口，合成键 Office/WPS 并不认。
		/// COM 不可用时返回 false，由调用方退回合成键。
		/// </summary>
		private bool InvokeComView(string method)
		{
			object app;
			object presentation;
			if (!BindSlideApplication(_hwnd, out app, out presentation))
			{
				return false;
			}
			object window = null;
			object view = null;
			try
			{
				window = MatchSlideWindow(app, _hwnd);
				if (window == null)
				{
					return false;
				}
				view = GetProperty(window, "View");
				if (view == null)
				{
					return false;
				}
				return InvokeMember(view, method, null);
			}
			catch (Exception ex)
			{
				Log.WriteDebug("WinEvent COM control failed: " + ex.Message);
				return false;
			}
			finally
			{
				// view/window 是反射取出的 RCW，与 Application 共享身份计数，不 Release。
			}
		}

		public override void NextPage()
		{
			if (InvokeComView("Next"))
			{
				RaiseNextSlide();
				return;
			}
			base.NextPage();
		}

		public override void PreviousPage()
		{
			if (InvokeComView("Previous"))
			{
				RaisePreviousSlide();
				return;
			}
			base.PreviousPage();
		}

		public override void Exit()
		{
			if (InvokeComView("Exit"))
			{
				return;
			}
			base.Exit();
		}

		/// <summary>
		/// 设置 Office / WPS **原生**指针类型（画笔 / 橡皮 / 鼠标）。
		/// 非自实现批注模式下，笔与橡皮靠演示程序自己的原生指针实现，
		/// 必须真正把 View.PointerType 写进去；只改本地字段没有任何作用
		/// （基类的默认实现是空壳，COM 与 ROT 通道都是真调用）。
		/// </summary>
		public override PpSlideShowPointerType PointerType
		{
			get { return base.PointerType; }
			set
			{
				base.PointerType = value;
				object app;
				object presentation;
				if (!BindSlideApplication(_hwnd, out app, out presentation))
				{
					return;
				}
				object window = null;
				object view = null;
				try
				{
					window = MatchSlideWindow(app, _hwnd);
					if (window == null)
					{
						return;
					}
					view = GetProperty(window, "View");
					if (view == null)
					{
						return;
					}
					view.GetType().InvokeMember("PointerType", BindingFlags.SetProperty, null, view,
						new object[] { (int)value });
				}
				catch (Exception ex)
				{
					Log.WriteDebug("WinEvent set PointerType failed: " + ex.Message);
				}
				// view/window 是反射取出的 RCW，与 Application 共享身份计数，不 Release。
			}
		}

		/// <summary>
		/// 设置原生笔颜色。Office 不允许在非画笔态设笔色，
		/// 因此先把指针切成画笔再写颜色（与 COM、ROT 通道保持一致）。
		/// </summary>
		public override void SetPointerColor(int color)
		{
			PointerType = PpSlideShowPointerType.ppSlideShowPointerPen;
			object app;
			object presentation;
			if (!BindSlideApplication(_hwnd, out app, out presentation))
			{
				return;
			}
			object window = null;
			object view = null;
			object pointerColor = null;
			try
			{
				window = MatchSlideWindow(app, _hwnd);
				if (window == null)
				{
					return;
				}
				view = GetProperty(window, "View");
				if (view == null)
				{
					return;
				}
				pointerColor = GetProperty(view, "PointerColor");
				if (pointerColor == null)
				{
					return;
				}
				pointerColor.GetType().InvokeMember("RGB", BindingFlags.SetProperty, null, pointerColor,
					new object[] { color });
			}
			catch (Exception ex)
			{
				Log.WriteDebug("WinEvent SetPointerColor failed: " + ex.Message);
			}
		}

		/// <summary>从 Office / WPS 读回当前原生笔颜色，供 UI 显示。</summary>
		public override void UpdatePointerColor()
		{
			object app;
			object presentation;
			if (!BindSlideApplication(_hwnd, out app, out presentation))
			{
				return;
			}
			object window = null;
			object view = null;
			object pointerColor = null;
			try
			{
				window = MatchSlideWindow(app, _hwnd);
				if (window == null)
				{
					return;
				}
				view = GetProperty(window, "View");
				if (view == null)
				{
					return;
				}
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
		}

		/// <summary>
		/// 复位原生笔颜色。本方法由 ShowEnd 调用，此时放映已结束、
		/// 放映窗口可能已失效，此时只复位缓存值，下次放映重新读取。
		/// </summary>
		public override void ResetPointerColor()
		{
			Color color = PenSettings.DefaultColor;
			PointerColor = color;
			if (!IsShowing)
			{
				return;
			}
			SetPointerColor((color.B << 16) | (color.G << 8) | color.R);
		}

		/// <summary>
		/// 按放映窗口所属软件选择 Application 并绑定。
		/// Office 与 WPS 同时打开时，两边都注册了 PowerPoint.Application，
		/// 固定顺序试 ProgID 会绑到另一个软件 → 页码/页数全错。
		/// 这里先用放映窗口的进程判断是 WPS 还是 Office，再只试对应的 ProgID/CLSID。
		/// </summary>
		private static bool BindSlideApplication(IntPtr showHwnd, out object app, out object presentation)
		{
			app = null;
			presentation = null;
			string showPath = ProcessHelper.GetSlideShowProcessPathByWindow(showHwnd);
			bool isWps = false;
			if (!string.IsNullOrWhiteSpace(showPath))
			{
				string lower = showPath.ToLowerInvariant();
				isWps = lower.Contains("wpp") || lower.Contains("wps") || lower.Contains("kingsoft");
			}

			List<string> progIds = new List<string>();
			List<string> clsids = new List<string>();
			if (isWps)
			{
				progIds.Add("KWPP.Application");
				clsids.Add("44720441-94BF-4940-926D-4F38FECF2A48");
			}
			else
			{
				progIds.Add("PowerPoint.Application");
				clsids.Add("91493441-5A91-11CF-8700-00AA0060263B");
			}
			// 放映窗口所属软件判断不出来时，两个都试一遍（先 WPS 后 Office）。
			if (string.IsNullOrWhiteSpace(showPath))
			{
				progIds.Add("KWPP.Application");
				progIds.Add("PowerPoint.Application");
				clsids.Add("44720441-94BF-4940-926D-4F38FECF2A48");
				clsids.Add("91493441-5A91-11CF-8700-00AA0060263B");
			}

			List<Guid> tried = new List<Guid>();
			foreach (string progId in progIds)
			{
				object candidate = null;
				try
				{
					candidate = Marshal.GetActiveObject(progId);
					if (TryAcceptApp(candidate, showHwnd, out app, out presentation))
					{
						return true;
					}
				}
				catch
				{
				}
				Guid clsid;
				if (CLSIDFromProgID(progId, out clsid) == 0 && !tried.Contains(clsid))
				{
					tried.Add(clsid);
					candidate = GetActiveObjectByClsid(clsid);
					if (TryAcceptApp(candidate, showHwnd, out app, out presentation))
					{
						return true;
					}
				}
			}
			foreach (string text in clsids)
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
				object candidate = GetActiveObjectByClsid(clsid);
				if (TryAcceptApp(candidate, showHwnd, out app, out presentation))
				{
					return true;
				}
			}
			return false;
		}

		private static bool TryAcceptApp(object candidate, IntPtr showHwnd, out object app, out object presentation)
		{
			app = null;
			presentation = null;
			if (candidate == null)
			{
				return false;
			}
			// 参照 Pinco / COM增强通道：Application 对象本身就要接受下来，
			// 放映状态另外用 SlideShowWindows 判定。
			// 之前要求 ActivePresentation 非空，WPS 空壳对象被直接拒绝 →
			// 永远绑不上 → 页码恒为 1/1。
			object active = GetProperty(candidate, "ActivePresentation");
			if (active == null)
			{
				object windows = GetProperty(candidate, "SlideShowWindows");
				int count = ToInt(GetProperty(windows, "Count"));
				if (count > 0)
				{
					object window = GetIndexedProperty(windows, "Item", 1);
					if (window != null)
					{
						active = GetProperty(window, "Presentation");
					}
				}
			}
			// 关键校验：这个 Application 必须真的有放映窗口，且放映窗口属于
			// 目标窗口所在的软件。Office/WPS 同时打开时，两边都能通过
			// GetActiveObject 拿到 Application，只看「有演示文稿」会绑错。
			// 注意：这里的窗口对象是 RCW，与后续读取共用身份计数，不能 Release。
			object showWindow = MatchSlideWindow(candidate, showHwnd);
			if (showWindow == null)
			{
				return false;
			}
			app = candidate;
			presentation = active;
			ProcessHelper.UpdatePptVersionFromApplication(
				GetStringProperty(candidate, "Path"), GetStringProperty(candidate, "Version"));
			return true;
		}

		private static object MatchSlideWindow(object app, IntPtr expectedHwnd)
		{
			object windows = GetProperty(app, "SlideShowWindows");
			int count = ToInt(GetProperty(windows, "Count"));
			object matched = null;
			object first = null;
			for (int i = 1; i <= count; i++)
			{
				object item = GetIndexedProperty(windows, "Item", i);
				if (item == null)
				{
					continue;
				}
				if (first == null)
				{
					first = item;
				}
				IntPtr hwnd = ToIntPtr(GetProperty(item, "HWND"));
				if (expectedHwnd != IntPtr.Zero && hwnd == expectedHwnd)
				{
					matched = item;
					break;
				}
				// 不 Release 中间 RCW：它与 Application 的 RCW 共享身份计数，
				// 提前释放后续再取会报"COM 对象已分离"。
			}
			// COM 拿不到 HWND 或与窗口检测句柄不一致时，仍用第一个放映窗口读页码。
			// Application 已按「放映窗口所属进程」选定，同一软件下取第一个放映窗口即可。
			if (matched == null && first != null)
			{
				matched = first;
			}
			return matched;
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
		/// Item 是**带索引的属性**，必须用 BindingFlags.InvokeMethod 调用；
		/// 用 GetProperty + 索引参数在本机 Office 上会抛 DISP_E_MEMBERNOTFOUND，
		/// 被 catch 吞掉后返回 null → 放映窗口取不到 → 页码/翻页/结束放映全失效。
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
			long raw = 0;
			try
			{
				raw = Convert.ToInt64(value, CultureInfo.InvariantCulture);
			}
			catch
			{
				raw = 0;
			}
			return raw == 0 ? IntPtr.Zero : new IntPtr(raw);
		}

		private static void Release(object value)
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
				// 释放失败不影响页码读取。
			}
		}

		private static object GetActiveObjectByClsid(Guid clsid)
		{
			try
			{
				object instance;
				// oleaut32 的导出名是 GetActiveObject；必须显式指定 EntryPoint，
				// 否则会按方法名找入口点并抛 EntryPointNotFoundException。
				return GetActiveObjectByClsIdNative(ref clsid, IntPtr.Zero, out instance) == 0 ? instance : null;
			}
			catch
			{
				return null;
			}
		}

		private static object CreateInstanceByClsid(Guid clsid)
		{
			try
			{
				object instance;
				Guid iid = new Guid("00000000-0000-0000-C000-000000000046");
				return CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out instance) == 0 ? instance : null;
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

		[DllImport("ole32.dll", PreserveSig = true)]
		private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
			ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);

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
