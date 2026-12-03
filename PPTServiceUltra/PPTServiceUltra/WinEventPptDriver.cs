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

		protected override IntPtr FindShowWindow()
		{
			IntPtr hwnd = ProcessHelper.FindSlideShowWindow();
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
			// 用了 Microsoft.Office.Interop.PowerPoint 命名空间后 Application 有歧义，
			// 这里明确指向 WPF 的 Application。
			System.Windows.Application current = System.Windows.Application.Current;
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

		private static bool TryReadSlideInfoFromCom(IntPtr expectedHwnd, out int page, out int total)
		{
			page = 0;
			total = 0;
			object app;
			object presentation;
			// 按放映窗口所属软件挑 Application：Office/WPS 同时打开时，
			// 固定顺序试 ProgID 会绑到另一个软件，读出错误的页码/页数。
			if (!BindSlideApplication(expectedHwnd, out app, out presentation))
			{
				return false;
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
					return false;
				}
				view = GetProperty(window, "View");
				slide = GetProperty(view, "Slide");
				page = ToInt(GetProperty(slide, "SlideIndex"));
				if (page == 0)
				{
					page = ToInt(GetProperty(view, "CurrentShowPosition"));
				}
				// 总页数：优先用放映窗口自己的 Presentation（空壳 Application 拿不到），
				// 退而用绑定的 Application 的 ActivePresentation，
				// 再退而用窗口的 Presentation 的 Slides。
				object windowPresentation = GetProperty(window, "Presentation");
				if (windowPresentation != null)
				{
					slides = GetProperty(windowPresentation, "Slides");
					total = ToInt(GetProperty(slides, "Count"));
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
	}
}
