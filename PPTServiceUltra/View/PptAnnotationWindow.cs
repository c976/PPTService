using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using PPTServiceUltra.Ink.Core.Windows.Shell;
using PPTServiceUltra.Paint.DesktopMode;
using PPTServiceUltra.Paint.Framework;

namespace PPTServiceUltra
{
	/// <summary>
	/// 独立透明批注窗口。
	/// 继承 PPTServiceUltra.Ink 里现成的 DesktopBoardWindow（= 桌面批注软件自带的
	/// PerformanceDesktopTransparentWindow + Board 组合），DWM 开启时用
	/// WindowChrome + WS_EX_LAYERED 纯透明背景，靠 WS_EX_TRANSPARENT 位切换命中：
	/// - 鼠标模式 SetTransparentHitThrough()（整窗穿透到 PPT）；
	/// - 笔/橡皮 SetTransparentNotHitThrough()（整窗捕获输入写字）。
	/// 与工具栏 MainWindow 分离，故窗口级穿透不会误伤工具栏按钮。
	/// </summary>
	internal class PptAnnotationWindow : DesktopBoardWindow
	{
		private bool _positioned;
		private bool _allowClose;

		/// <summary>窗口被程序主动关闭（放映结束/重置）而非用户 Alt+F4 时通知控制器清空引用。</summary>
		public event EventHandler WindowClosed;

		public PptAnnotationWindow()
		{
			// 不全局置顶：否则会盖住工具栏 MainWindow。用 SetWindowPos 显式控制 z 序。
			Topmost = false;
			ShowInTaskbar = false;
			// 独立窗口拿到键盘焦点时（笔/橡皮模式下焦点常被窗口或 InkBoard 抢走），
			// MainWindow 的 MainWindow_KeyDown 收不到按键 —— 原来翻页键只在那里转发。
			// 这里复用同一个转发方法，保证批注模式下键盘翻页/ESC 退出不失效。
			PreviewKeyDown += (s, e) => AnnotationController.HandleKeyDown(e.Key);
			// 笔/橡皮模式下本窗口整窗捕获输入，滚轮到不了 PPT，手动转发为翻页。
			PreviewMouseWheel += (s, e) =>
			{
				if (PptOperator.Instance == null || !PptOperator.Instance.IsShowing) return;
				if (e.Delta > 0) PptOperator.Instance.PreviousPage();
				else if (e.Delta < 0) PptOperator.Instance.NextPage();
				e.Handled = true;
			};
			// 独立窗口模式下批注 Board 在【本窗口】里，MainWindow 的 PreviewMouseDown
			// 收不到落在放映画面上的点击 —— 原来「点 Board 关掉颜色盘/滑杆弹窗」的
			// 链路因此失效（表现为弹窗失去焦点不关闭）。在这里补上：点在批注窗口上
			// 就关掉工具栏弹窗，等价于原来的行为。
			PreviewMouseDown += (s, e) =>
			{
				ViewHelper.BottomArea?.CloseToolPopups();
			// 点批注窗口时重挂层级链：被第三方窗口盖住后，这一击把
			// 放映 ← 批注 ← 工具栏 的 owner 链恢复到位。
			SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
			{
				if (ViewHelper.MainWindow != null && PptOperator.Instance != null && PptOperator.Instance.IsShowing)
				{
					AnnotationController.ApplyForegroundChain();
				}
			});
			};
			// 关闭保护：Alt+F4 / 系统菜单关闭都不允许（与 MainWindow 一致）；
			// 只有程序主动调 CloseForController() 才放行。
			Closing += (s, e) => { if (!_allowClose) e.Cancel = true; };
			// 窗口真正关闭后通知控制器清空引用：此前 WindowClosed 只声明/订阅、
			// 从未触发，导致已关闭窗口的引用一直留着，下次放映复用失效对象。
			Closed += (s, e) => WindowClosed?.Invoke(this, EventArgs.Empty);
			SourceInitialized += (s, e) =>
			{
				ApplyTaskbarVisibilityFix();
				IntPtr hwnd = new WindowInteropHelper(this).Handle;
				if (hwnd == IntPtr.Zero) return;
				HwndSource src = HwndSource.FromHwnd(hwnd);
				if (src != null)
				{
					src.AddHook(delegate(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
					{
						if (msg == 0x0010 /*WM_CLOSE*/||
							(msg == 0x0112 /*WM_SYSCOMMAND*/ && (wp.ToInt32() & 0xFFF0) == 0xF060 /*SC_CLOSE*/))
						{
							if (!_allowClose) { handled = true; return IntPtr.Zero; }
						}
						return IntPtr.Zero;
					});
				}
			};
		}

		/// <summary>程序主动关闭（放映结束/重置）时放行并通知控制器。</summary>
		public void CloseForController()
		{
			_allowClose = true;
			ExitFullScreenForHide();
			Close();
		}

		/// <summary>把窗口 Owner 设为 PPT 放映窗口，使其附着在放映窗口之上。</summary>
		public void AttachToSlideShow()
		{
			if (PptOperator.Instance == null)
			{
				return;
			}
			IntPtr hwnd = PptOperator.Instance.SlideShowWindowIntPtr;
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			try
			{
				WindowInteropHelper helper = new WindowInteropHelper(this);
				helper.EnsureHandle();
				helper.Owner = hwnd;
				// 设置 native Owner 后 WPF 可能重新加上 WS_EX_APPWINDOW，任务栏图标会回来。
				ApplyTaskbarVisibilityFix();
			}
			catch (Exception ex)
			{
				Log.WriteError("PptAnnotationWindow.AttachToSlideShow: " + ex.Message);
			}
		}

		/// <summary>
		/// 从任务栏 / Alt+Tab 隐藏批注窗口（与 MainWindow 的做法一致）。
		/// ShowInTaskbar=false 只对句柄创建前有效，这里在句柄已建后直接改
		/// GWL_EXSTYLE：加 WS_EX_TOOLWINDOW、清 WS_EX_APPWINDOW，并刷一次样式。
		/// </summary>
		private void ApplyTaskbarVisibilityFix()
		{
			try
			{
				IntPtr hwnd = new WindowInteropHelper(this).Handle;
				if (hwnd == IntPtr.Zero)
				{
					return;
				}
				uint exStyle = WindowsApi.GetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle);
				exStyle |= WindowsApi.WindowFlags.WsExToolWindow;
				exStyle &= ~WindowsApi.WindowFlags.WsExAppWindow;
				WindowsApi.SetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle, exStyle);
				// SWP_NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED：位置与 z 序保持不变。
				WindowsApi.SetWindowPos(hwnd, 0, 0, 0, 0, 0, 0x0037);
			}
			catch (Exception ex)
			{
				Log.WriteError("PptAnnotationWindow.ApplyTaskbarVisibilityFix: " + ex.Message);
			}
		}

		/// <summary>跟随 PPT 放映窗口的位置与大小（与 MainWindow.UpdateWindowRect 同算法）。</summary>
		public void FollowSlideShowWindow()
		{
			if (PptOperator.Instance == null || !PptOperator.Instance.IsShowing)
			{
				return;
			}
			IntPtr hwnd = PptOperator.Instance.SlideShowWindowIntPtr;
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			try
			{
				WindowRect rect;
				WindowsApi.GetWindowRect(new HandleRef(this, hwnd), out rect);
				double dpi = ScreenHelper.DpiFactor;
				Left = rect.Left / dpi;
				Top = rect.Top / dpi;
				Width = (rect.Right - rect.Left) / dpi;
				Height = (rect.Bottom - rect.Top) / dpi;
				if (!_positioned)
				{
					// 首次定位到放映窗口尺寸后进入全屏防护：去掉可最大化样式、
					// 禁用 DWM 最大化过渡、锁住窗口矩形，避免系统边缘手势把
					// 批注窗口顶成最大化并卡在半透明过渡态。StartFullScreen 幂等。
					FullScreenHelper.StartFullScreen(this);
				}
				_positioned = true;
			}
			catch (Exception ex)
			{
				Log.WriteError("PptAnnotationWindow.FollowSlideShowWindow: " + ex.Message);
			}
		}

		public bool IsPositioned { get { return _positioned; } }

		/// <summary>放映结束隐藏窗口时还原全屏状态，下一场放映可重新进入防护。</summary>
		public void ExitFullScreenForHide()
		{
			if (!_positioned)
			{
				return;
			}
			// 必须在内部兜底异常：窗口若被系统边缘手势（贴靠/最大化覆盖层）置于异常态，
			// EndFullScreen 里的 SetWindowPlacement / TransformFromDevice 会抛异常。
			// 此前它直接外抛，会挡住调用方随后的 Hide()/Close()，导致批注窗口残留且仍可书写。
			try
			{
				FullScreenHelper.EndFullScreen(this);
			}
			catch (Exception ex)
			{
				Log.WriteError("PptAnnotationWindow.ExitFullScreenForHide: " + ex.Message);
			}
			finally
			{
				// 无论还原是否成功都复位：下一场放映会重新走 StartFullScreen 建立防护，
				// 避免带着已失效的 attached 属性进入下一场。
				_positioned = false;
			}
		}

		// 只用基类的窗口级命中切换；Board 的 Mode 由 AnnotationController 里的
		// _board.GotoXxx() 设置（挂进来的 Board 是 _board.InkBoard，不是基类自己 new 的）。
		public void SetPenetration(bool penetrate)
		{
			if (penetrate)
			{
				SetTransparentHitThrough();       // 鼠标模式：整窗穿透到 PPT
			}
			else
			{
				SetTransparentNotHitThrough();    // 笔/橡皮：整窗捕获输入
			}
		}
	}
}
