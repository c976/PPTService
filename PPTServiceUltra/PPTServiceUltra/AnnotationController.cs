using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace PPTServiceUltra
{
	/// <summary>
	/// 批注层控制器：把 PPT 小工具的工具栏（鼠标 / 笔 / 橡皮 / 颜色）与 PPT 翻页事件
	/// 接到 PPTServiceUltra.Ink 里的原版桌面批注白板 Board 控件上。
	///
	/// 与原版桌面批注一致的能力：
	///  - 压感软笔：DefaultDesktopBoardModesProvider 的 SoftPenInputFromBoardWritingMode；
	///  - 手势橡皮：EraserMode + EraserGestureFilter（Initializer 里注册）；
	///  - 鼠标模式：Board.IsHitTestVisible=false，点击穿透到 PPT；
	///  - 逐页笔迹：GoToSlide，PPT 翻页（含不通过小工具的翻页）时同步切换。
	///
	/// 批注层（Board 控件）直接挂在小工具主窗口 MainWindow 的视觉树里、处于最底层，
	/// 工具栏按钮在其之上——WPF 单窗口命中测试让按钮永远可点、空白处才落到 Board，
	/// 不再需要独立的 Topmost 窗口与 SetWindowPos 跨窗口抢 z 序（此前正是这里引发了
	/// 触控画第一笔卡死与「批注层盖住按钮」）。
	/// </summary>
	public static class AnnotationController
	{
		public enum Mode
		{
			Mouse,
			Pen,
			Eraser
		}

		private static AnnotationBoard _board;
		private static Window _toolbarWindow;

		/// <summary>独立透明批注窗口（用 WS_EX_TRANSPARENT 切换命中）。</summary>
		private static PptAnnotationWindow _annotationWindow;

		/// <summary>独立窗口模式总开关，与 AnnotationBoard.UseIndependentBoardWindow 保持一致。</summary>
		public static readonly bool UseIndependentBoardWindow = AnnotationBoard.UseIndependentBoardWindow;
		private static int _currentPageIndex = 1;
		private static Color _color = PenSettings.DefaultColor;
		private static double _thickness = PenSettings.PenWeight;
		private static Mode _currentMode = Mode.Mouse;

		/// <summary>最近一次右键按下的时间（Tick），用于识别「右键菜单导致的假 ShowEnd」。</summary>
		private static long _lastContextMenuTick;
		/// <summary>右键保护期：这段时间内到达的 ShowEnd 视为右键菜单抖动，不清笔迹。</summary>
		private static readonly int ContextMenuGuardMilliseconds = 1200;

		/// <summary>
		/// 开关：鼠标模式给工具栏挂 WS_EX_NOACTIVATE（点击不激活、不抢 PPT 前台），
		/// 笔 / 橡皮模式移除，让工具栏能持有焦点以防横滑被 PPT 当成翻页手势。
		/// false = 完全回退到旧行为（只用 SetForegroundWindow 切焦点）。
		/// </summary>
		public static readonly bool UseNoActivateByMode = true;

		public static bool IsEnabled { get; private set; }

		/// <summary>当前笔迹颜色（自实现批注的真值来源；Office 指针类型为 None 时 PptOperator.PointerColor 不可信）。</summary>
		public static Color CurrentColor
		{
			get { return _color; }
		}

		/// <summary>当前笔迹粗细（移植自桌面批注的三档粗细，两个白板共用）。</summary>
		public static double CurrentThickness
		{
			get { return _thickness; }
		}

		public static Mode CurrentMode
		{
			get { return _currentMode; }
			private set { _currentMode = value; }
		}

		/// <summary>
		/// 传入小工具主窗口：批注层 Board 作为它视觉树最底层的子元素挂入。
		/// </summary>
		public static void Attach(Window toolbarWindow)
		{
			_toolbarWindow = toolbarWindow;
			if (_toolbarWindow == null)
			{
				return;
			}
			// 按当前模式初始化 NOACTIVATE 状态：放映开始默认是鼠标模式，
			// 若不在挂接时设置，窗口会一直处于「可激活」状态直到用户第一次切模式。
			try
			{
				SetNoActivateForMode(_currentMode == Mode.Mouse,
					new WindowInteropHelper(_toolbarWindow).Handle);
			}
			catch { }
			_toolbarWindow.Closed += delegate { Close(); };
			try
			{
				_currentPageIndex = Math.Max(1, PptOperator.Instance.CurrentShowPosition);
			}
			catch
			{
				_currentPageIndex = 1;
			}
		}

		private static MainWindow Toolbar
		{
			get { return _toolbarWindow as MainWindow; }
		}

		private static void EnsureBoard()
		{
			if (_board != null)
			{
				return;
			}
			_board = new AnnotationBoard();
			// 这里不再负责挂层：挂层统一放到 SetEnabled()，因为它依赖 Toolbar，
			// 而 Toolbar 可能晚于 Board 出现（见下方 SetEnabled 的说明）。
			// 把用户当前选择的颜色 / 粗细应用到新建的 Board
			// （Board 构造里用的是默认红色与默认粗细）。
			_board.SetInkColor(_color);
			_board.SetInkThickness(_thickness);
		}

		public static void SetEnabled(bool enable)
		{
			IsEnabled = enable;
			if (!enable)
			{
				Close();
				return;
			}
			// 自实现批注启用时，Office/WPS 自身的指针必须回到「无」，
			// 否则鼠标模式下点击穿透到 PPT 会同时触发 Office 原生画笔。
			try
			{
				PptOperator.Instance.PointerType =
					Microsoft.Office.Interop.PowerPoint.PpSlideShowPointerType.ppSlideShowPointerNone;
			}
			catch
			{
				// 放映未开始，忽略。
			}
			PptOperator.Instance.PointerColor = _color;
			EnsureBoard();
			if (_board != null)
			{
				// 每次 SetEnabled 都确保 Board 挂到当前工具栏窗口（幂等）。
				// 关键场景：/settingmode 冷启动时没有 PPT、也就没有工具栏，
				// 但打开设置仍会走 ApplyCurrent → SetEnabled(true) 创建 Board，
				// 那时 Toolbar=null 无法挂层，Board 悬空。之后放映创建工具栏再
				// SetEnabled(true) 时 EnsureBoard 因 _board 已存在直接返回，若挂层
				// 还留在 EnsureBoard 里就永远不会补挂，表现为笔和橡皮完全写不出。
				// 现在把挂层移到这里，放映时必定重新挂到新的 MainWindow。
				if (UseIndependentBoardWindow)
				{
					// 独立窗口模式：Board 挂到独立透明窗口，工具栏 MainWindow 不含批注层。
					if (_annotationWindow == null)
					{
						PptAnnotationWindow win = new PptAnnotationWindow();
						// 用户/系统关闭窗口时清空引用，下次放映才能重建
						// （已关闭的 Window.Show() 无效，否则表现为此后写不出笔迹）。
						win.WindowClosed += delegate { _annotationWindow = null; };
						_annotationWindow = win;
						_annotationWindow.Content = _board.InkBoard;
						// 只在首次创建时 Attach：重复 Attach 会抬高 z 序盖住工具栏。
						_annotationWindow.AttachToSlideShow();
					}
					_annotationWindow.FollowSlideShowWindow();
					if (!_annotationWindow.IsVisible)
					{
						_annotationWindow.Show();
					}
				}
				else
				{
					MainWindow main = Toolbar;
					if (main != null)
					{
						main.SetAnnotationLayer(_board.InkBoard);
					}
				}
				_board.InkBoard.Visibility = Visibility.Visible;
				_board.GoToSlide(_currentPageIndex - 1);
				_lastFocusMode = null;
				SetMode(_currentMode);
			}
		}

		/// <summary>放映结束只隐藏批注层，不改变用户的批注方式配置。</summary>
		/// <summary>
		/// 事件驱动地重挂层级链（放映开始 / 翻页 / 点击批注窗口时调用）。
		/// 先同步批注窗口位置尺寸到放映窗口，再重建 owner 链；不再由每 tick 抢 z 序。
		/// </summary>
		public static void ApplyForegroundChain()
		{
			if (!UseIndependentBoardWindow || _annotationWindow == null)
			{
				return;
			}
			// 板中板打开时不抢层级：此时前台是板中板自己的窗口，
			// 重挂放映层级会打断它、还可能引起批注层闪动。
			if (ViewHelper.BottomArea != null && ViewHelper.BottomArea.IsInnerBoardWindowShowing)
			{
				return;
			}
			_annotationWindow.FollowSlideShowWindow();
			// 假 ShowEnd（右键菜单导致）曾把批注窗口 Hide 掉以让出菜单，
			// 菜单关闭后若放映仍在继续，这里要把批注窗口重新显示出来。
			// 真放映结束时 IsShowing=false，不会走到这里，不影响正常 Hide。
			if (!_annotationWindow.IsVisible &&
				PptOperator.Instance != null && PptOperator.Instance.IsShowing)
			{
				_annotationWindow.Show();
			}
			WindowStateHelper.SetForegroundChain(_toolbarWindow, _annotationWindow);
		}

		/// <summary>
		/// 右键按下时同步打时间戳（不投递、不碰窗口），确保随后到达的假 ShowEnd
		/// 一定能读到保护期标志，不受 BeginInvoke 投递顺序影响。
		/// </summary>
		public static void MarkContextMenuDown()
		{
			_lastContextMenuTick = DateTime.Now.Ticks;
		}

		/// <summary>
		/// 右键菜单即将弹出时临时让出批注窗口：只隐藏窗口、绝不清笔迹。
		/// 独立批注窗口以 owner 链挂在放映之上，笔模式下会盖住 PowerPoint 的
		/// 原生右键菜单（WinEvent/COMPlus 通道下尤其明显）。右键期间先收起，
		/// RightUp 后再由 ResumeForContextMenu 恢复。
		/// </summary>
		public static void SuspendForContextMenu()
		{
			if (!UseIndependentBoardWindow || _annotationWindow == null)
			{
				return;
			}
			try
			{
				if (_annotationWindow.IsVisible)
				{
					_annotationWindow.Hide();
				}
			}
			catch (Exception ex)
			{
				Log.WriteError("AnnotationController.SuspendForContextMenu: " + ex.Message);
			}
		}

		/// <summary>右键菜单关闭后恢复批注窗口（放映仍在继续时）。不清笔迹。</summary>
		public static void ResumeForContextMenu()
		{
			if (!UseIndependentBoardWindow || _annotationWindow == null)
			{
				return;
			}
			if (PptOperator.Instance == null || !PptOperator.Instance.IsShowing)
			{
				return;
			}
			try
			{
				if (!_annotationWindow.IsVisible)
				{
					_annotationWindow.Show();
				}
			}
			catch (Exception ex)
			{
				Log.WriteError("AnnotationController.ResumeForContextMenu: " + ex.Message);
			}
		}

		public static void Hide()
		{
			// 结束放映的清理必须逐项兜底：本方法由 ShowEnd 的 BeginInvoke 回调调用，
			// 外层 TryCatchAction 只包住「投递委托」这一步，回调内抛出的异常它抓不到，
			// 会导致后续 ResetModeToMouse 等整条链中断。任一步失败都不能挡住其余清理。
			// 【精准判断右键菜单】Hide() 由 ShowEnd 的 BeginInvoke 异步执行。
			// ROT/WinEvent/COMPlus 通道下右键弹出菜单的瞬间会误投递 ShowEnd → 走到这里，
			// 放映其实根本没结束。若判定为右键引发的假 ShowEnd，整个清理都不能做
			// （清笔迹、折叠批注窗口、改穿透态都会破坏批注），直接返回；
			// 批注窗口的临时让位/恢复完全由 SuspendForContextMenu / ResumeForContextMenu 管理。
			bool menuOpen = false;
			try
			{
				menuOpen = WindowsApi.IsPopupMenuOpen();
			}
			catch { }
			// 双保险：右键保护期内（RightDown 刚发生）也视为假 ShowEnd。
			// BeginInvoke 的 Hide 可能晚于菜单关闭执行，此时菜单检测为 false，
			// 靠时间戳仍能识别出这是右键引发的抖动。
			bool inContextMenuGuard =
				_lastContextMenuTick > 0 &&
				(DateTime.Now.Ticks - _lastContextMenuTick) < TimeSpan.TicksPerMillisecond * ContextMenuGuardMilliseconds;
			if (menuOpen || inContextMenuGuard)
			{
				return;
			}
			if (_board != null)
			{
				// 清掉本场【所有页】批注（ClearSlides），不是只清当前页（CleanInk）。
				try
				{
					_board.ClearSlides();
				}
				catch (Exception ex)
				{
					Log.WriteError("AnnotationController.Hide ClearSlides: " + ex.Message);
				}
				try
				{
					if (_board.InkBoard != null)
					{
						_board.InkBoard.Visibility = Visibility.Collapsed;
					}
				}
				catch (Exception ex)
				{
					Log.WriteError("AnnotationController.Hide Collapse: " + ex.Message);
				}
			}
			if (UseIndependentBoardWindow && _annotationWindow != null)
			{
				PptAnnotationWindow win = _annotationWindow;
				// 先把批注窗口切回穿透态：即使 Hide 失败，也不会继续吃掉写字/触控输入，
				// 避免「结束放映后批注窗口残留且还能写」。
				try
				{
					win.SetPenetration(true);
				}
				catch (Exception ex)
				{
					Log.WriteError("AnnotationController.Hide SetPenetration: " + ex.Message);
				}
				// 泵一帧渲染，让「已清空」的空白画面真正画出来再隐藏，避免下场闪旧笔迹。
				try
				{
					System.Windows.Application.Current.Dispatcher.Invoke(
						(Action)(() => { }), System.Windows.Threading.DispatcherPriority.Render);
				}
				catch { }
				try
				{
					win.Hide();
				}
				catch (Exception ex)
				{
					Log.WriteError("AnnotationController.Hide HideWindow: " + ex.Message);
				}
			}
		}

		/// <summary>
		/// 放映中的键盘翻页转发（ESC 退出、PgUp/←/↑ 上一页、PgDn/→/↓ 下一页）。
		/// 原来只挂在 MainWindow 的 MainWindow_KeyDown 上；独立批注窗口模式下，
		/// 笔/橡皮焦点常被独立窗口或 InkBoard 抢走，MainWindow 收不到按键 → 翻页失效。
		/// 现在 MainWindow 与独立批注窗口都调用本方法，谁拿到焦点都能转发。
		/// </summary>
		public static void HandleKeyDown(Key key)
		{
			if (key == Key.Escape)
			{
				PptOperator.Instance.Exit();
				return;
			}
			if (key == Key.Prior || key == Key.Left || key == Key.Up)
			{
				PptOperator.Instance.PreviousPage();
			}
			else if (key == Key.Next || key == Key.Right || key == Key.Down)
			{
				PptOperator.Instance.NextPage();
			}
		}

		/// <summary>
		/// 放映结束 / 放映中断：把批注模式复位成「鼠标」。
		/// 工具栏的 UpdateButtonState(None) 只改了 UI，不改这里的话下次放映 SetEnabled()
		/// 会用旧的 _currentMode(Pen/Eraser) 把 Board 切回笔，出现「界面显示鼠标、实际是笔」。
		/// </summary>
		public static void ResetModeToMouse()
		{
			// 只复位状态与已有 Board，不走 SetMode → EnsureBoard，
			// 避免在放映结束时反而重新创建/挂上批注层。
			_currentMode = Mode.Mouse;
			_lastFocusMode = null;
			if (_board != null)
			{
				_board.GotoSelect();
			}
			// 回到鼠标模式：恢复 NOACTIVATE，避免窗口停留在可激活态抢焦点。
			if (_toolbarWindow != null)
			{
				try
				{
					SetNoActivateForMode(true, new WindowInteropHelper(_toolbarWindow).Handle);
				}
				catch { }
			}
		}

		public static void Close()
		{
			MainWindow main = Toolbar;
			// 关批注窗口前必须先解除工具栏对它的 WPF Owner 依赖。
			// SetForegroundChain 把工具栏 Owner 设成批注窗口（放映←批注←工具栏链），
			// WPF 关闭 Owner 会连带关闭 owned window —— 若直接关批注窗口，工具栏会
			// 被一起带走或进入异常态，表现为此后放映工具栏永久不显示、只能重启程序。
			if (UseIndependentBoardWindow && _annotationWindow != null && main != null)
			{
				if (ReferenceEquals(main.Owner, _annotationWindow))
				{
					main.Owner = null;
				}
				// 放映仍在继续（只是从自实现批注切到 Office 批注）：工具栏重新附着
				// 到放映窗口，避免失去 owner 约束后被编辑窗口顶上来。
				if (PptOperator.Instance != null && PptOperator.Instance.IsShowing)
				{
					WindowStateHelper.MakeAppAbovePpt(main);
				}
			}
			if (_board != null)
			{
				if (main != null)
				{
					main.RemoveAnnotationLayer();
				}
				_board = null;
			}
			if (_annotationWindow != null)
			{
				_annotationWindow.CloseForController();
				_annotationWindow = null;
			}
		}

		private static Mode? _lastFocusMode;

		public static void SetMode(Mode mode)
		{
			_currentMode = mode;
			if (!IsEnabled)
			{
				return;
			}
			EnsureBoard();
			if (_board == null)
			{
				return;
			}
			// 顺序与 DesktopBoardWindow 一致：先切窗口命中态，再切 Board 内容。
			// 品课不闪的关键：切模式只切 WS_EX_TRANSPARENT 位 + Board.Mode，
			// 不改 Board.Background（避免触发 WPF 重绘）。我们照做，不用 WM_SETREDRAW
			// （冻结重绘会让笔迹渲染变卡，实测得不偿失）。
			if (UseIndependentBoardWindow && _annotationWindow != null)
			{
				_annotationWindow.SetPenetration(mode == Mode.Mouse);
			}
			if (mode == Mode.Mouse)
			{
				_board.GotoSelect();
			}
			else if (mode == Mode.Pen)
			{
				_board.GotoInk();
			}
			else
			{
				_board.GotoEraser();
			}
			ApplyFocusForMode(mode);
		}

		/// <summary>
		/// 按模式动态切换工具栏的 WS_EX_NOACTIVATE：
		/// - 鼠标模式：挂上，点工具栏不会把窗口激活到 PPT 前面，PPT 保持前台、原生翻页正常；
		/// - 笔 / 橡皮：移除，让工具栏能被 SetForegroundWindow 激活持有焦点，防横滑误翻页。
		/// 用 SWP_FRAMECHANGED 令样式立即生效；NOACTIVATE 位避免本次调用改变激活态。
		/// </summary>
		private static void SetNoActivateForMode(bool noActivate, IntPtr hwnd)
		{
			if (!UseNoActivateByMode || hwnd == IntPtr.Zero)
			{
				return;
			}
			try
			{
				uint exStyle = WindowsApi.GetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle);
				uint newStyle = noActivate
					? (exStyle | WindowsApi.WindowFlags.WsExNoActivate)
					: (exStyle & ~WindowsApi.WindowFlags.WsExNoActivate);
				if (newStyle == exStyle)
				{
					return;
				}
				WindowsApi.SetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle, newStyle);
				// 0x0037 = NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED
				WindowsApi.SetWindowPos(hwnd, 0, 0, 0, 0, 0, 0x0037);
			}
			catch (Exception ex)
			{
				Log.WriteError("SetNoActivateForMode failed: " + ex.Message);
			}
		}

		/// <summary>
		/// 让前台焦点跟随批注模式，解决「附着模式下手写横滑误触发 PowerPoint 翻页」：
		/// PowerPoint 只在自己是前台活动窗口时才响应左右滑动翻页手势。
		/// 笔 / 橡皮模式必须让批注窗口持有焦点，PPT 失焦后手写横滑就不会被它当成翻页；
		/// 鼠标模式把焦点还给 PPT，保留 PowerPoint 原生翻页（方向键 / 翻页笔 / 触屏滑动），
		/// 与全局置顶模式的表现一致。仅在模式真正变化时设一次，不每 tick 抢焦点。
		/// debug 模拟放映没有真实 PPT 窗口，跳过。
		/// </summary>
		private static void ApplyFocusForMode(Mode mode, bool force = false)
		{
			if (DebugMode.IsEnabled || _toolbarWindow == null)
			{
				return;
			}
			if (_lastFocusMode == mode && !force)
			{
				return;
			}
			_lastFocusMode = mode;
			try
			{
				IntPtr hwnd = new WindowInteropHelper(_toolbarWindow).Handle;
				if (mode == Mode.Mouse)
				{
					// 鼠标模式：挂 NOACTIVATE，工具栏点按钮不激活到 PPT 前面；焦点还给 PPT，
					// PowerPoint 原生翻页照常（方向键 / 翻页笔 / 横滑）。
					SetNoActivateForMode(true, hwnd);
					IntPtr ppt = PptOperator.Instance.SlideShowWindowIntPtr;
					if (ppt != IntPtr.Zero)
					{
						WindowsApi.SetForegroundWindow(ppt);
					}
				}
				else if (hwnd != IntPtr.Zero)
				{
					// 笔 / 橡皮：先移除 NOACTIVATE，工具栏才能被激活持有焦点，
					// PPT 失焦 → 手写横滑不被识别成翻页手势。
					SetNoActivateForMode(false, hwnd);
					WindowsApi.SetForegroundWindow(hwnd);
					// 诊断：焦点是否真的落到工具栏（前台锁可能拒绝 SetForegroundWindow）。
					IntPtr fg = WindowsApi.GetForegroundWindow();
					if (fg != hwnd)
					{
						Log.WriteError("[FocusDiag] Pen/Eraser 切焦点失败: fg=" + fg + " hwnd=" + hwnd);
					}
					// SetForegroundWindow 只设「前台窗口」，不保证键盘焦点落在 WPF 窗口上。
					// 若键盘焦点不在 MainWindow，MainWindow_KeyDown 收不到翻页键，
					// 自实现批注下翻页笔/键盘翻页就失效（鼠标模式焦点在 PPT、走原生翻页故正常）。
					// 显式在 UI 线程把键盘焦点给工具栏，让翻页键能被捕获并转发到 PPT COM。
					System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
					{
						try
						{
							_toolbarWindow.Focus();
							// MainWindow 样式原本 Focusable=False，Focus() 会静默失败；
							// XAML 已覆盖为 True，这里再用 Keyboard.Focus 确保键盘焦点落到工具栏，
							// 否则 PreviewKeyDown 收不到翻页键（自实现批注下翻页笔失效的根因）。
							System.Windows.Input.Keyboard.Focus(_toolbarWindow);
						}
						catch
						{
							// 焦点设置失败不影响批注本身。
						}
					}));
				}
			}
			catch (Exception)
			{
				// 焦点设置失败不影响批注本身。
			}
		}

		/// <summary>
		/// 打开/关闭缩略图面板时，MainWindow 原本会把焦点还给 PPT；自实现笔/橡皮模式下
		/// 必须把焦点拉回工具栏，否则 PPT 前台时会把缩略图上的上下滑动识别成原生翻页。
		/// </summary>
		public static void RestoreFocusForSelfAnnotation()
		{
			if (!UserConfigManager.Load().UseSelfAnnotation || CurrentMode == Mode.Mouse)
			{
				return;
			}
			ApplyFocusForMode(CurrentMode, true);
		}

		/// <summary>
		/// 缩略图面板/板中板等工具面板打开期间，工具栏自己持有焦点，
		/// 与当前批注模式无关；否则 PPT 前台会把面板上的滑动当成原生翻页。
		/// </summary>
		public static void KeepToolbarFocus()
		{
			if (DebugMode.IsEnabled || _toolbarWindow == null)
			{
				return;
			}
			try
			{
				IntPtr hwnd = new WindowInteropHelper(_toolbarWindow).Handle;
				if (hwnd != IntPtr.Zero)
				{
					WindowsApi.SetForegroundWindow(hwnd);
				}
				System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
				{
					try
					{
						_toolbarWindow.Focus();
						System.Windows.Input.Keyboard.Focus(_toolbarWindow);
					}
					catch
					{
						// 焦点设置失败不影响面板显示。
					}
				}));
			}
			catch (Exception)
			{
				// 焦点设置失败不影响面板显示。
			}
		}

		public static void SetColor(Color color)
		{
			_color = color;
			// 定时器在自实现批注下不再调 PptOperator.UpdatePointerColor()（COM），
			// 这里手动同步普通属性，保证颜色盘与板中板画笔颜色正确。
			// PptOperator.Instance 由 App.OnStartup 赋值，启动早期可能为 null。
			if (PptOperator.Instance != null)
			{
				PptOperator.Instance.PointerColor = color;
			}
			if (_board != null)
			{
				_board.SetInkColor(color);
			}
		}

		/// <summary>设置笔迹粗细，同步主批注层与板中板（两者共用同一真值源）。</summary>
		public static void SetThickness(double thickness)
		{
			_thickness = thickness;
			if (_board != null)
			{
				_board.SetInkThickness(thickness);
			}
		}

		/// <summary>清除当前页全部笔迹（对应桌面批注橡皮弹窗的滑杆清屏）。</summary>
		public static void ClearCurrentPage()
		{
			if (_board != null)
			{
				_board.CleanInk();
			}
		}

		/// <summary>撤销主批注层当前页的上一笔（仅当前页，独立撤销栈）。</summary>
		public static void UndoCurrentPage()
		{
			if (_board != null)
			{
				_board.Undo();
			}
		}

		/// <summary>还原主批注层当前页刚撤销的一笔（仅当前页）。</summary>
		public static void RedoCurrentPage()
		{
			if (_board != null)
			{
				_board.Redo();
			}
		}

		/// <summary>
		/// 重新放映 / 切换到新 PPT 时清掉上一场的全部笔迹。
		/// Board 按页累计 Slide，若不清除，结束放映再放映、或换一份 PPT 时旧笔迹仍会残留。
		/// 一场放映内的翻页只走 ShowPage（保留逐页笔迹），不调用本方法。
		/// </summary>
		public static void Reset()
		{
			if (_board != null)
			{
				_board.ClearSlides();
			}
		}

		/// <summary>
		/// 放映结束：把笔色与粗细复位为默认值，并同步到主批注层 Board 与 Office 指针色缓存。
		/// 只改纯状态与已有 Board，不走 SetColor → 避免在放映结束时反而重新挂上批注层。
		/// 板中板有自己独立的 Board，由 InnerBoardWindow.ResetPenSettings() 单独复位。
		/// </summary>
		public static void ResetPenSettings()
		{
			// 色盘首色随批注模式切换：自实现 9 色板首色 #FFF14527，Office 原生仍是旧红。
			// 复位勾选态时要用当前模式的首色，否则 Office 模式下会对不上任何一项。
			_color = PenSettings.GetDefaultColor(UserConfigManager.Load().UseSelfAnnotation);
			_thickness = PenSettings.PenWeight;
			if (PptOperator.Instance != null)
			{
				// 同时复位 Office 原生画笔颜色缓存与 COM 指针色（不改指针类型）。
				PptOperator.Instance.ResetPointerColor();
			}
			if (_board != null)
			{
				_board.SetInkColor(_color);
				_board.SetInkThickness(_thickness);
			}
		}

		/// <summary>
		/// 判断一次鼠标按下的来源是否落在自实现批注的绘制层 Board 上。
		/// 用来区分「用户确实要在幻灯片上落第一笔」与「误点弹窗 / 工具栏 / 窗口空白」：
		/// 只有落在 Board 的按下才收起颜色盘 / 清屏滑杆，其余位置一律不关，避免误触。
		/// </summary>
		public static bool IsPointerOnAnnotationBoard(DependencyObject source)
		{
			var board = _board == null ? null : _board.InkBoard;
			DependencyObject dep = source;
			if (board != null)
			{
				while (dep != null)
				{
					if (ReferenceEquals(dep, board))
					{
						return true;
					}
					dep = VisualTreeHelper.GetParent(dep);
				}
				return false;
			}
			// Office 原生批注下没有批注层：退回「点击落在主窗口可视树」的判定，
			// 保证点窗口外仍能收起弹窗。Popup 内容在独立 HWND 的可视树里（根不是
			// Window），因此弹窗内空白不会命中；工具栏按钮要排除，否则会破坏开合 toggle。
			while (dep != null)
			{
				if (dep is ButtonBase || dep is Slider || dep is Thumb)
				{
					return false;
				}
				if (dep is Window)
				{
					return true;
				}
				dep = VisualTreeHelper.GetParent(dep);
			}
			return false;
		}

		/// <summary>PPT 翻页（含不通过小工具的翻页）时切换到对应页的笔迹。</summary>
		public static void ShowPage(int pageIndex)
		{
			if (pageIndex < 1)
			{
				pageIndex = 1;
			}
			_currentPageIndex = pageIndex;
			if (_board != null)
			{
				_board.GoToSlide(pageIndex - 1);
			}
		}
	}
}
