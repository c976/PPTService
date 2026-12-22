using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PPTServiceUltra.Core.Windows;
using Microsoft.Office.Interop.PowerPoint;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
	public partial class MainWindow : Window, IComponentConnector
	{
		private Gesture _gesture;

		private bool _isAnalyzing;

		private int _currentPageIndex;

		/// <summary>
		/// 缩略图点击设置的权威页码（>0 表示有一笔待消费）。
		/// 缩略图点击会同步 ShowPage(num)，随后 COM NextSlide 事件异步到达且可能读到滞后的
		/// CurrentShowPosition；用这个一次性标志让该次 COM 事件沿用权威页码，避免把批注切回旧页。
		/// 翻页笔 / 键盘翻页不设此标志，仍走 COM 值。
		/// </summary>
		private int _thumbnailJumpPage;

		/// <summary>
		/// 程序化设置 ListBox.SelectedIndex（翻页跟随、列表重建）期间抑制
		/// SelectionChanged —— 否则 WPF 异步排队的事件会在重新订阅后到达，
		/// 被当成「用户点缩略图」触发 GotoSlide，让 PPT 自动播放下一个动画。
		///
		/// 用计数器而非布尔：放映启动时 Subscribe 的「延后清抑制」回调，和翻页跟随的
		/// Cancel/Subscribe 配对会交错；布尔标志下先到的清标志回调会把另一路尚未结束的
		/// 抑制提前解除，滞后的 SelectionChanged 就漏过去触发 GotoSlide（巨大 PPT 稳定
		/// 复现的自动翻页）。计数器保证只有最外层配对全部结束后才真正放行。
		/// </summary>
		private int _suppressDepth;

		/// <summary>
		/// PowerPoint 右键菜单打开期间为真。菜单弹出时演示程序会把指针临时切成箭头，
		/// 若此时 300ms tick 仍按 COM PointerType 刷新工具栏视觉，笔模式会被误刷成
		/// 「鼠标」。菜单期间暂停指针同步，RightUp 后恢复。
		/// </summary>
		private bool _rightMenuOpen;

		/// <summary>
		/// 缩略图切页事件（SelectionChanged）的生命周期开关：
		/// 只在放映初始化完成（DoAfterAnalyzePpt）后才允许绑定，结束放映（ShowEnd）立即解绑。
		/// 这样初始化/结束放映期间程序化设置 SelectedIndex 时事件根本未订阅，
		/// 不会有 WPF 异步排队的 SelectionChanged 被误当成「用户点缩略图」触发 GotoSlide
		/// （PPT 自动翻页 / 自动播放下一个动画，且无埋点无日志）。
		/// </summary>
		private bool _slideListReady;
		private bool _slideListSelectionSubscribed;

		private string _prePptFilePath;

		/// <summary>是否允许窗口真正关闭；仅系统注销/关机或程序内部主动退出时置 true。</summary>
		private bool _allowClose;

		private static readonly int TimerSpan = 300;

		private static readonly int ReleaseTimerSpan = 6000;

		private readonly DispatcherTimer _releaseTimer;

		// 工具栏收起 / 拉起状态：只影响中心工具栏，翻页按钮始终保留。
		private bool _toolbarCollapsed;
		private bool _toolbarAnimating;

		public static readonly DependencyProperty SlideItemsProperty = DependencyProperty.Register("SlideItems", typeof(ObservableCollection<SlideItem>), typeof(MainWindow), new PropertyMetadata((object)null));

		private bool IsTransparent => Opacity < 0.1;

		public bool IsExiting { get; set; }

		public DispatcherTimer UpdateTimer { get; set; }

		public bool IsNeedUpdateTimer { get; set; } = true;

		public bool IsLeftSlideManagerViewShowed { get; set; }

		public bool IsRightSlideManagerViewShowed { get; set; }

		public ObservableCollection<SlideItem> SlideItems
		{
			get
			{
				return (ObservableCollection<SlideItem>)GetValue(SlideItemsProperty);
			}
			set
			{
				SetValue(SlideItemsProperty, value);
			}
		}

		public MainWindow()
		{
			InitializeComponent();
			DataContext = this;
			// 主窗口是常驻工具栏，禁止用户用 Alt+F4 / 系统菜单 / 任务栏等常规途径关掉它，
			// 并从 Alt+Tab 中隐藏（见 EnableCloseProtection）。
			EnableCloseProtection();
			UpdateTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(TimerSpan)
			};
			UpdateTimer.Tick += UpdateTimerTick;
			_releaseTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(ReleaseTimerSpan)
			};
			_releaseTimer.Tick += ReleaseTimerTick;
			Loaded += MainWindow_Loaded;
			PreviewKeyDown += MainWindow_KeyDown;
			PreviewMouseDown += MainWindow_PreviewMouseDown;
			SizeChanged += MainWindow_SizeChanged;
			LocationChanged += MainWindow_LocationChanged;
			ManipulationBoundaryFeedback += (object s, ManipulationBoundaryFeedbackEventArgs e) =>
			{
				e.Handled = true;
			};
			LeftSlideListBox.ManipulationBoundaryFeedback += (object s, ManipulationBoundaryFeedbackEventArgs e) =>
			{
				e.Handled = true;
			};
			RightSlideListBox.ManipulationBoundaryFeedback += (object s, ManipulationBoundaryFeedbackEventArgs e) =>
			{
				e.Handled = true;
			};
		}

		/// <summary>
		/// 启用主窗口关闭保护：拦截 Closing / WM_SYSCOMMAND(SC_CLOSE) / WM_CLOSE，
		/// 阻止 Alt+F4、标题栏关闭、任务栏右键关闭、任务管理器「结束任务」等常规关闭途径；
		/// 并给窗口加 WS_EX_TOOLWINDOW，从 Alt+Tab 与任务栏中隐藏。
		/// 系统注销 / 关机（WM_QUERYENDSESSION / WM_ENDSESSION）与程序内部
		/// 显式调用 AllowClose() 仍可正常退出，避免卡住系统。
		/// </summary>
		public void EnableCloseProtection()
		{
			Closing += MainWindow_Closing;
			SourceInitialized += MainWindow_SourceInitialized;
			System.Windows.Application.Current.SessionEnding += delegate { _allowClose = true; };
		}

		/// <summary>程序内部需要真正退出时（如调试模式结束放映）放行一次关闭。</summary>
		public void AllowClose()
		{
			_allowClose = true;
		}

		private void MainWindow_Closing(object sender, CancelEventArgs e)
		{
			if (!_allowClose)
			{
				e.Cancel = true;
			}
		}

		private void MainWindow_SourceInitialized(object sender, EventArgs e)
		{
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			// 保留原有的 WS_EX_LAYERED（透明窗口必需），只追加 TOOLWINDOW、清掉 APPWINDOW。
			uint exStyle = WindowsApi.GetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle);
			exStyle |= WindowsApi.WindowFlags.WsExToolWindow;
			exStyle &= ~WindowsApi.WindowFlags.WsExAppWindow;
			// 默认靠 Owner 关系保持在 PPT 放映窗口之上，不进全局置顶组；
			// 「批注窗口始终置顶（兼容旧版）」开关打开时，Loaded 阶段会重新置上该位。
			exStyle &= ~WindowsApi.WindowFlags.WsExTopmost;
			WindowsApi.SetWindowLong(hwnd, WindowsApi.WindowFlags.GwlExstyle, exStyle);
			// SWP_FRAMECHANGED 让样式立即生效（NOMOVE/NOSIZE/NOZORDER/NOACTIVATE 保持位置与层级）。
			WindowsApi.SetWindowPos(hwnd, 0, 0, 0, 0, 0, 0x0037);
			HwndSource source = HwndSource.FromHwnd(hwnd);
			if (source != null)
			{
				source.AddHook(MainWindow_WndProc);
			}
		}

		private IntPtr MainWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
		{
			if (msg == WindowsApi.WindowFlags.WmQueryEndSession || msg == WindowsApi.WindowFlags.WmEndSession)
			{
				_allowClose = true;
			}
			else if (!_allowClose)
			{
				if (msg == WindowsApi.WindowFlags.WmClose ||
					(msg == WindowsApi.WindowFlags.WmSysCommand &&
					 (wParam.ToInt32() & 0xFFF0) == WindowsApi.WindowFlags.ScClose))
				{
					handled = true;
				}
			}
			return IntPtr.Zero;
		}

		private void MainWindow_Loaded(object sender, RoutedEventArgs e)
		{
			// Office 原生批注下点击 PPT 放映窗口不会进入本窗口的路由事件，
			// 用全局鼠标按下兜底收起工具栏弹窗（处理器内部只在该模式生效）。
			if (MouseHelper.Instance != null)
			{
				MouseHelper.Instance.Down += GlobalMouseDownForOfficeAnnotation;
				// PowerPoint 放映时右键会弹出原生菜单，菜单/焦点切换可能把附着的
				// 工具栏压到放映窗口后面；这里用全局右键轮询做兜底恢复。
				MouseHelper.Instance.RightDown += RightDownForPptContextMenu;
				MouseHelper.Instance.RightUp += RightUpForPptContextMenu;
			}
			// 翻页按钮位置交由用户配置决定（默认沿用程序原逻辑），运行时切换也复用此方法。
			ApplyPageTurningLayout();
			BottomCenterButtonGrid.Children.Add(ViewHelper.BottomArea);
			AnnotationController.Attach(this);
			AnnotationController.SetEnabled(UserConfigManager.Load().UseSelfAnnotation);
			Width = SystemParameters.PrimaryScreenWidth;
			Height = SystemParameters.PrimaryScreenHeight;
			// 构造时不订阅缩略图切页事件：放映尚未初始化，列表还没重建完成。
			// 改为在 DoAfterAnalyzePpt（初始化完成）后订阅、ShowEnd（结束放映）时退订。
			// 默认走 Office/WPS 原生翻页：不创建自定义手势（也不订阅鼠标消息）。
			// 只有代码级开关 UseCustomGesturePageTurn=true 时才启用工具的鼠标手势翻页。
			if (Gesture.UseCustomGesturePageTurn)
			{
				_gesture = new Gesture();
				_gesture.ChangeGestureScope();
			}
			WindowsApi.SetPopupParameter();
			PptOperator.Instance.ShowBegin += _pptOperatorShowBegin;
			PptOperator.Instance.ShowEnd += _pptOperatorShowEnd;
			PptOperator.Instance.NextSlide += PptOperatorNextSlide;
			// 应用用户配置：工具栏按钮显隐/顺序、翻页按钮位置
			UserConfigManager.ApplyCurrent();
		}


		/// <summary>
		/// 把自实现批注的绘制层（Board 控件）挂到视觉树最底层；传入 null 即移除。
		/// 工具栏按钮网格位于其之上，WPF 单窗口命中测试保证按钮永远可点。
		/// </summary>
		public void SetAnnotationLayer(UIElement layer)
		{
			AnnotationHost.Child = layer;
		}

		/// <summary>
		/// 移除自实现批注绘制层。
		/// </summary>
		public void RemoveAnnotationLayer()
		{
			AnnotationHost.Child = null;
		}

		/// <summary>
		/// 按用户配置决定翻页按钮放在「两边」还是「底部」，并把缩略图导航面板对齐到对应位置。
		/// 仅将当前生效的那一对翻页控件加入可视树，避免网格透明度动画同时影响两套控件。
		/// </summary>
		public void ApplyPageTurningLayout()
		{
			string layout = UserConfigManager.GetPageTurningLayout();

			if (LeftCenterButtonGrid.Children.Contains(ViewHelper.LeftArea))
			{
				LeftCenterButtonGrid.Children.Remove(ViewHelper.LeftArea);
			}
			if (RightCenterButtonGrid.Children.Contains(ViewHelper.RightArea))
			{
				RightCenterButtonGrid.Children.Remove(ViewHelper.RightArea);
			}
			if (LeftBottomButtonGrid.Children.Contains(ViewHelper.LeftBottomArea))
			{
				LeftBottomButtonGrid.Children.Remove(ViewHelper.LeftBottomArea);
			}
			if (RightBottomButtonGrid.Children.Contains(ViewHelper.RightBottomArea))
			{
				RightBottomButtonGrid.Children.Remove(ViewHelper.RightBottomArea);
			}

			// 不显示翻页按钮：仅移除四块翻页区域控件即可，缩略图导航面板保持原逻辑。
			if (layout == "None")
			{
				return;
			}

			bool useBottom = layout == "Bottom";
			if (useBottom)
			{
				LeftBottomButtonGrid.Children.Add(ViewHelper.LeftBottomArea);
				RightBottomButtonGrid.Children.Add(ViewHelper.RightBottomArea);
				LeftSlideManagerViewGrid.RenderTransformOrigin = new Point(0.5, 1.0);
				RightSlideManagerViewGrid.RenderTransformOrigin = new Point(0.5, 1.0);
				LeftSlideManagerViewGrid.VerticalAlignment = VerticalAlignment.Bottom;
				RightSlideManagerViewGrid.VerticalAlignment = VerticalAlignment.Bottom;
			}
			else
			{
				LeftCenterButtonGrid.Children.Add(ViewHelper.LeftArea);
				RightCenterButtonGrid.Children.Add(ViewHelper.RightArea);
				LeftSlideManagerViewGrid.RenderTransformOrigin = new Point(0.0, 0.5);
				RightSlideManagerViewGrid.RenderTransformOrigin = new Point(1.0, 0.5);
				LeftSlideManagerViewGrid.VerticalAlignment = VerticalAlignment.Center;
				RightSlideManagerViewGrid.VerticalAlignment = VerticalAlignment.Center;
			}
		}

		private void MainWindow_LocationChanged(object sender, EventArgs e)
		{
			ResetPreWindowRect();
		}

		private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
		{
			AdjustFontSizeAndStyle();
		}

		public void _pptOperatorShowBegin(object sender, EventArgs e)
		{
			// 【假 ShowBegin 守卫】右键菜单弹出瞬间，ROT 驱动的 window-only fallback
			// 会在误投递 ShowEnd 后又补发一次 ShowBegin（日志已证实同一秒内
			// ShowEnd→ShowBegin→Hide）。这个假 ShowBegin 里的 Show()/SetForegroundWindow/
			// ApplyForegroundChain 会抢焦点，把正打开的右键菜单弄消失。
			// 只用右键时间戳判断，不用菜单窗口检测：WPF 的 Popup（颜色盘、设置窗口
			// 下拉框）原生类也是 #32768，若用它判断会把真放映误跳过 → 工具栏不显示。
			if (AnnotationController.IsInContextMenuGuard())
			{
				return;
			}
			// 显示态（Show + Opacity）先行，且用独立 try 保护：
			// 本方法有两个订阅者（MainWindow 自身 + ViewHelper.Instance_ShowBegin 的
			// 「窗口已存在只刷新」分支），放映开始时常被调用两次；外层 TryCatchAction
			// 会吞掉任何一步的异常。此前 UpdateWindowRect / ApplyPageTurningLayout /
			// ResetToolbarCollapsedState 都排在 Show 之前，任一抛异常（放映刚启动时
			// 放映窗口 HWND 无效、或控件正被另一条路径搬移/重建）都会让 Show/Opacity
			// 被跳过 —— 表现为「PPT_ShowBegin 埋点有、AnalyzePpt 也跑了，但工具栏不显示」。
			// 把显示态提到最前并单独兜底，保证无论后续哪一步失败，工具栏至少先可见。
			SyntacticSugar.TryCatchAction(() =>
			{
				SyntacticSugar.CurrentDispatcherInvoke(() =>
				{
					IsExiting = false;
					Show();
					Opacity = 1.0;
				});
			});

			KpInstallHook();

			SyntacticSugar.TryCatchAction(() =>
			{
				WindowStateHelper.UpdateWindowRect(this);
				Task.Factory.StartNew(() =>
				{
					McuService.ForbiddenAndroidPen();
				});
				SyntacticSugar.CurrentDispatcherInvoke(() =>
				{
					// ResetToolbarCollapsedState 会写 BottomCenterButtonGrid / PullupButton 等 UI 元素，
					// 必须在 UI 线程执行。放映开始事件来自 COM 后台线程，直接调用会抛
					// InvalidOperationException（调用线程无法访问此对象），异常被 TryCatchAction
					// 吞掉后 Show()/Opacity=1 都不会执行 —— 表现为重新放映后工具栏不显示。
					// 每场放映都按当前演示程序重排翻页按钮：Office/WPS 切换时
					// PptVersionManager 会变（Office2016+ 底部，其余两侧），但工具栏窗口
					// 是同一个、不会重建，此前只在构造/改设置时排一次，导致换软件后按钮
					// 停留在上次的位置（或要等 3~5s 某处触发才跳过去）。
					ApplyPageTurningLayout();
					ResetToolbarCollapsedState();
					_releaseTimer?.Stop();
					// 不再 Activate() 抢前台：把焦点留给 PPT 放映窗口，翻页笔 / 方向键
					// 由 PowerPoint 原生处理（debug 由模拟放映窗口处理），也不会把用户
					// 刚打开的第三方窗口焦点顶掉。z 序改由 Owner 关系保证「只在 PPT 之上」。
					// 注：笔 / 橡皮模式下 SetEnabled → ApplyFocusForMode 会把焦点夺回工具栏，
					// 翻页键改由 MainWindow_KeyDown 转发 COM（见 AnnotationController）。
					// 独立窗口模式的工具栏 Owner 由下面的 ApplyForegroundChain 挂到批注窗口，
					// 这里先不挂放映窗口，避免两次 Owner 赋值相互覆盖。
					if (!AnnotationBoard.UseIndependentBoardWindow)
					{
						WindowStateHelper.MakeAppAbovePpt(this);
					}
					// 放映开始先把 PPT 设为前台，工具栏作为 owned window 随之浮到放映之上
					// （去掉这行会导致「第一次放映工具栏不显示、要手动右键才出来」）。
					// 焦点随后由 SetEnabled → ApplyFocusForMode 拉回工具栏（自实现批注下），
					// 放映过程中若 PowerPoint 又抢走前台，由 UpdateTimer 的焦点兜底恢复。
					WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
					AdjustFontSizeAndStyle();
					ViewHelper.BottomArea?.InitializeBottomArea();
					// 批注层状态同步不依赖任何 COM 调用，必须先做且不受后面 COM 失败影响：
					// 之前这些都排在 SetPageIndex/ShowPage 等 COM 调用之后，放映刚启动时
					// 一个 RPC_E_CALL_REJECTED 就会跳过它们，导致工具栏显示了但批注层没启用、
					// 按钮选中态没同步（笔与鼠标同时选中 / 批注关不掉）。
					AnnotationController.SetEnabled(UserConfigManager.Load().UseSelfAnnotation);
					// 独立窗口模式：重挂「放映 ← 批注 ← 工具栏」owner 链，
					// 确保批注在放映之上、工具栏在批注之上。
					if (AnnotationBoard.UseIndependentBoardWindow)
					{
						AnnotationController.ApplyForegroundChain();
					}
					// 批注已在上一场结束时（AnnotationController.Hide → ClearSlides）清空，
					// 放映开始不再 Reset——避免开场重复清页拖慢启动。
					// 下面的 COM 调用各自独立保护，任何一个失败都只跳过它自己，
					// 不再中断整条工具栏/批注状态初始化链。
					// 新放映先无条件显示 1，再去读 COM 的真实页码：
					// 之前是先 TryComAction 读 CurrentShowPosition 再 SetPageIndex，
					// COM 未就绪时读失败被吞掉 → _currentPageIndex 保持上一场旧值 →
					// SetPageIndex 显示旧页码（用户实测「重置没成功、2~3s 后才正常」）。
					// 现在先显示 1 兜底，读到有效页码再覆盖；读不到就稳定停在 1。
					_currentPageIndex = 1;
					SetPageIndex(1);
					SyntacticSugar.TryComAction(() =>
					{
						int page = PptOperator.Instance.CurrentShowPosition;
						if (page > 0)
						{
							_currentPageIndex = page;
							SetPageIndex(page);
						}
					});
					SyntacticSugar.TryComAction(() => SetLeftRightOpacity());
					SyntacticSugar.TryComAction(() =>
						AnnotationController.ShowPage(_currentPageIndex));
				});
				// 每场放映都重新构建缩略图列表，不复用上一场的：
				// AnalyzePpt 里 pptFilePath == _prePptFilePath 且缓存命中时会跳过重建，
				// 导致重新放映（或同一文件编辑后再放映）残留上一场的缩略图。
				// 驱动层的 ResetForNewShow 已清 PptAnalyzer 的「已导出页」字典，
				// 这里再清路径标记，确保 AnalyzePpt 走重建分支。
				_prePptFilePath = null;
				SyntacticSugar.CurrentDispatcherBeginInvoke(AnalyzePpt);
			});
		}

		private void _pptOperatorShowEnd(object sender, EventArgs e)
		{
			KpUninstallHook();
			ShowEnd();
		}

		private void PptOperatorNextSlide(object sender, EventArgs e)
		{
			SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
			{
				if (!IsTransparent)
				{
					UpdatePageIndex();
				}
				// 自实现批注跟随 PPT 翻页切换对应页笔迹。
			// 若这次 NextSlide 由缩略图点击引起，沿用其权威页码（一次性消费），
			// 避免用可能滞后的 COM CurrentShowPosition 把刚切好的批注切回旧页；
			// 翻页笔 / 键盘翻页没有该标志，仍走 COM 值。
			int thumbnailJump = _thumbnailJumpPage;
			_thumbnailJumpPage = 0;
			int page = AnnotationBoard.UseIndependentBoardWindow && thumbnailJump > 0
				? thumbnailJump
				: PptOperator.Instance.CurrentShowPosition;
			AnnotationController.ShowPage(page);
			// 这里只同步页码与批注页，不重挂层级：
			// 翻页笔 / 放映原生翻页由演示程序自己完成，owner 链在放映开始时已建好，
			// 翻页不会打乱它；在 COM 事件里重挂反而每次都切一次 Topmost，
			// 是偶发闪动的来源。层级重挂只在工具主动发起翻页时做（见 PptOperator）。
			});
		}

		private void HighMaskButton_Click(object sender, RoutedEventArgs e)
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				HighMaskButton.Visibility = Visibility.Collapsed;
				PlayHiddenLeftSlideManagerViewStoryboard();
				PlayHiddenRightSlideManagerViewStoryboard();
			IsLeftSlideManagerViewShowed = false;
			IsRightSlideManagerViewShowed = false;
			RestorePptOrAnnotationFocus();
			FridayReporter.ReportEventImmediately(EventID.CenterRegionHiddenThumbnailListBox);
			});
		}

		private void LowMaskButton_Click(object sender, MouseButtonEventArgs e)
		{
			ViewHelper.InnerBoardWindow.HiddenWindow();
			FridayReporter.ReportEventImmediately(EventID.CenterRegionHiddenInnerBoard);
		}

		private void ShowLeftSlideManagerView_OnCompleted(object sender, EventArgs e)
		{
			IsLeftSlideManagerViewShowed = true;
			HighMaskButton.Visibility = Visibility.Visible;
			(Resources["ShowLeftCenterButtonGridStoryBoard"] as Storyboard)?.Begin();
			SyntacticSugar.CurrentDispatcherBeginInvoke(DispatcherPriority.Background, UpdatePageIndex);
			RestorePptOrAnnotationFocus(true);
			PptAnalyzer.CurrentShowPosition = _currentPageIndex;
			// 二维码已全量导出则直接复用；否则只导出当前可见范围（用户拉到哪里导哪里）。
			// 放映开场 ResetForNewShow 已清缓存强制重建，这里不再 Reset（否则会清掉二维码导出的图片）。
			if (!PptAnalyzer.IsAnalyzeOver())
			{
				PptAnalyzer.EnsureThumbnailsInRange(_currentPageIndex, 8);
			}
		}

		private void ShowRightSlideManagerView_OnCompleted(object sender, EventArgs e)
		{
			IsRightSlideManagerViewShowed = true;
			HighMaskButton.Visibility = Visibility.Visible;
			(Resources["ShowRightCenterButtonGridStoryBoard"] as Storyboard)?.Begin();
			SyntacticSugar.CurrentDispatcherBeginInvoke(DispatcherPriority.Background, UpdatePageIndex);
			RestorePptOrAnnotationFocus(true);
			PptAnalyzer.CurrentShowPosition = _currentPageIndex;
			// 同左侧：二维码已全量导出则复用，否则按需导出。
			if (!PptAnalyzer.IsAnalyzeOver())
			{
				PptAnalyzer.EnsureThumbnailsInRange(_currentPageIndex, 8);
			}
		}

		private void HiddenLeftSlideManagerView_OnCompleted(object sender, EventArgs e)
		{
			IsLeftSlideManagerViewShowed = false;
			HighMaskButton.Visibility = Visibility.Collapsed;
			PlayHiddenLeftCenterButtonGridStoryboard();
			RestorePptOrAnnotationFocus();
			PptAnalyzer.StopAnalyzeAllAsyn();
		}

		private void HiddenRightSlideManagerView_OnCompleted(object sender, EventArgs e)
		{
			IsRightSlideManagerViewShowed = false;
			HighMaskButton.Visibility = Visibility.Collapsed;
			PlayHiddenRightCenterButtonGridStoryboard();
			RestorePptOrAnnotationFocus();
			PptAnalyzer.StopAnalyzeAllAsyn();
		}

		public void PlayHiddenLeftSlideManagerViewStoryboard()
		{
			if (IsLeftSlideManagerViewShowed)
			{
				PlayStoryboard(PptVersionManager.IsOffice2016OrLater ? "HiddenLeftBottomSlideManagerViewStoryboard" : "HiddenLeftSlideManagerViewStoryboard");
			}
		}

		public void PlayHiddenRightSlideManagerViewStoryboard()
		{
			if (IsRightSlideManagerViewShowed)
			{
				PlayStoryboard(PptVersionManager.IsOffice2016OrLater ? "HiddenRightBottomSlideManagerViewStoryboard" : "HiddenRightSlideManagerViewStoryboard");
			}
		}

		/// <summary>设置里切换「自动淡化」后立即生效：关闭时立刻恢复不透明，开启时重启淡化计时。</summary>
		public void ApplyPageButtonFadeState(bool autoFade)
		{
			if (autoFade)
			{
				PlayHiddenLeftCenterButtonGridStoryboard();
				PlayHiddenRightCenterButtonGridStoryboard();
				return;
			}
			KeepPageButtonsOpaque(LeftCenterButtonGrid, LeftBottomButtonGrid,
				RightCenterButtonGrid, RightBottomButtonGrid);
		}

		/// <summary>放映中一段时间未点翻页按钮后淡化；受「自动淡化」设置控制。</summary>
		private void KeepPageButtonsOpaque(params FrameworkElement[] targets)
		{
			foreach (FrameworkElement target in targets)
			{
				if (target == null)
				{
					continue;
				}
				// 移除正在运行的淡化动画，避免 7 秒后仍把按钮降到 0.3。
				target.BeginAnimation(UIElement.OpacityProperty, null);
				target.Opacity = 1.0;
			}
		}

		public void PlayHiddenLeftCenterButtonGridStoryboard()
		{
			if (!UserConfigManager.Load().AutoFadePageButtons)
			{
				KeepPageButtonsOpaque(LeftCenterButtonGrid, LeftBottomButtonGrid);
				return;
			}
			(Resources["HiddenLeftCenterButtonGridStoryBoard"] as Storyboard)?.Begin();
		}

		public void PlayHiddenRightCenterButtonGridStoryboard()
		{
			if (!UserConfigManager.Load().AutoFadePageButtons)
			{
				KeepPageButtonsOpaque(RightCenterButtonGrid, RightBottomButtonGrid);
				return;
			}
			(Resources["HiddenRightCenterButtonGridStoryBoard"] as Storyboard)?.Begin();
		}

		public void PlayStoryboard(string storyBoardName)
		{
			if (Width > 3800.0)
			{
				(Resources[storyBoardName + "3800"] as Storyboard)?.Begin();
			}
			if (Width > 1440.0 && Width <= 3800.0)
			{
				(Resources[storyBoardName + "1440"] as Storyboard)?.Begin();
			}
			if (Width > 0.0 && Width <= 1440.0)
			{
				(Resources[storyBoardName + "0"] as Storyboard)?.Begin();
			}
		}

		/// <summary>收起中心工具栏（结束放映按钮右侧的按钮触发），翻页按钮不动。</summary>
		public void CollapseToolbar()
		{
			if (_toolbarCollapsed || _toolbarAnimating)
			{
				return;
			}
			_toolbarCollapsed = true;
			_toolbarAnimating = true;
			BottomCenterButtonGrid.IsHitTestVisible = false;
			PullupButton.IsHitTestVisible = false;
			(Resources["HideToolbarStoryboard"] as Storyboard)?.Begin();
		}

		/// <summary>点底部中央的拉起按钮恢复工具栏。</summary>
		public void ExpandToolbar()
		{
			if (!_toolbarCollapsed || _toolbarAnimating)
			{
				return;
			}
			_toolbarCollapsed = false;
			_toolbarAnimating = true;
			PullupButton.IsHitTestVisible = false;
			(Resources["HideToolbarPullupStoryboard"] as Storyboard)?.Begin();
		}

		/// <summary>新一场放映 / 放映结束：无条件回到展开状态，避免上一场残留。</summary>
		public void ResetToolbarCollapsedState()
		{
			string[] names = { "HideToolbarStoryboard", "ShowToolbarStoryboard", "ShowToolbarPullupStoryboard", "HideToolbarPullupStoryboard" };
			foreach (string name in names)
			{
				(Resources[name] as Storyboard)?.Stop(this);
			}
			_toolbarCollapsed = false;
			_toolbarAnimating = false;
			BottomCenterButtonGrid.Visibility = Visibility.Visible;
			BottomCenterButtonGrid.Opacity = 1.0;
			BottomCenterButtonGrid.IsHitTestVisible = true;
			((TranslateTransform)BottomCenterButtonGrid.RenderTransform).Y = 0.0;
			PullupButton.Visibility = Visibility.Collapsed;
			PullupButton.Opacity = 0.0;
			PullupButton.IsHitTestVisible = false;
		}

		private void PullupToolbar_OnClick(object sender, RoutedEventArgs e)
		{
			ExpandToolbar();
		}

		private void HideToolbarStoryboard_OnCompleted(object sender, EventArgs e)
		{
			_toolbarAnimating = false;
			BottomCenterButtonGrid.Visibility = Visibility.Collapsed;
			if (!_toolbarCollapsed)
			{
				return;
			}
			PullupButton.Visibility = Visibility.Visible;
			PullupButton.IsHitTestVisible = true;
			(Resources["ShowToolbarPullupStoryboard"] as Storyboard)?.Begin();
		}

		private void ShowToolbarStoryboard_OnCompleted(object sender, EventArgs e)
		{
			_toolbarAnimating = false;
			BottomCenterButtonGrid.Opacity = 1.0;
			BottomCenterButtonGrid.IsHitTestVisible = true;
			((TranslateTransform)BottomCenterButtonGrid.RenderTransform).Y = 0.0;
			PullupButton.Visibility = Visibility.Collapsed;
			PullupButton.IsHitTestVisible = false;
		}

		private void HideToolbarPullupStoryboard_OnCompleted(object sender, EventArgs e)
		{
			PullupButton.Visibility = Visibility.Collapsed;
			if (_toolbarCollapsed || !_toolbarAnimating)
			{
				return;
			}
			BottomCenterButtonGrid.Visibility = Visibility.Visible;
			BottomCenterButtonGrid.Opacity = 0.0;
			BottomCenterButtonGrid.IsHitTestVisible = true;
			(Resources["ShowToolbarStoryboard"] as Storyboard)?.Begin();
		}

		public void UpdatePageIndex()
		{
			// 全量导出期间跳过周期页码 COM 读取：Slide.Export 正占演示程序主线程，
			// 此时读页码要和导出排队，拖慢点击/书写。
			// 但用户主动翻页是明确操作，补一次同步：
			// - Next/Previous：manualPage=0，下面读一次 COM 取真实页码；
			// - GotoSlide：manualPage 是权威目标页，直接采用，不再读 COM。
			// 导出结束后下一次 tick 自动恢复常规刷新。
			int manualPage = PptAnalyzer.ConsumeManualPageSync();
			if (PptAnalyzer.IsExportingAll && manualPage < 0)
			{
				return;
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				// 缩略图列表项数与实际页数不一致时重建。
				//
				// COM 首次就绪需要一两秒，InitListBoxItem()（只在 AnalyzePpt 末尾调一次）
				// 执行时 PptOperator.Instance.SlidesCount 可能还是 1，
				// 于是缩略图面板只建了 1 项；等 COM 就绪、拿到真实页数后没人重建。
				// 【关键】只在分析已完成（_isAnalyzing=false）时才重建：
				// 分析未完成时字典可能为空，重建会得到空列表。
				// 但页码刷新**不能**被 _isAnalyzing 挡住 —— 页码来自 COM，与缩略图导出无关。
				// 之前整个方法在 _isAnalyzing=true 时直接 return，导致缩略图导出期间
				// （页数多时要几秒）页码一直停在上一场，用户要手动点缩略图才更新。
				int total = PptOperator.Instance.SlidesCount;
				if (!_isAnalyzing && total > 1 && SlideItems != null && SlideItems.Count < total)
				{
					InitListBoxItem();
				}

				// 手动 GotoSlide 使用权威目标页；手动上/下页和无手动请求时仍读 COM。
				_currentPageIndex = manualPage > 0 ? manualPage : PptOperator.Instance.CurrentShowPosition;
				if (_currentPageIndex <= PptOperator.Instance.SlidesCount)
				{
					if (_currentPageIndex <= 0)
					{
						_currentPageIndex = 1;
					}
					SetPageIndex(_currentPageIndex);
					UpdateSlideListBoxIndex(_currentPageIndex);
				}
			});
		}

		private void UpdateButtonState()
		{
			ViewHelper.BottomArea.IsInnerBoardWindowShowing = ViewHelper.InnerBoardWindow.IsShowing;
			if (ViewHelper.BottomArea.IsSelfAnnotationActive)
			{
				// 自实现批注下按钮状态由工具栏自己维护；Office 指针类型已不再代表当前模式，
				// 若继续用它刷新，300ms 定时器会把笔/橡皮立刻重置回「鼠标」。
				return;
			}
			// PPT 忙时 COM 会被拒绝（RPC_E_CALL_REJECTED）。退避期间跳过本轮探测，
			// 既不刷日志也不让 300ms 定时器反复阻塞 UI 线程；按钮状态由用户操作直接更新。
			// 右键菜单打开期间也跳过：演示程序会把指针临时切成箭头，若此时读 PointerType
			// 刷工具栏视觉，笔/橡皮模式会被误刷成「鼠标」（右键后笔模式丢失）。
			if (!SyntacticSugar.IsComBusy && !_rightMenuOpen)
			{
				PptOperator.Instance.UpdatePointerColor();
				if (!ViewHelper.InnerBoardWindow.IsShowing)
				{
					ViewHelper.BottomArea.UpdateButtonState(PptOperator.Instance.PointerType);
				}
			}
		}

		private void UpdateWindowOpacity()
		{
			// 页码刷新独立于缩略图分析：页数多的 PPT 导出要几秒，
			// 期间 _isAnalyzing=true，若把 UpdatePageIndex 放在这个判断里，
			// 页码会一直停在上一场、用户要手动点缩略图才更新。
			// 页码来自 COM，与导出无关，无条件刷新（UpdatePageIndex 内部只对
			// 「列表重建」做 _isAnalyzing 保护）。
			//
			// 【关键】原来写的是 if (IsTransparent && IsShowing)：放映时工具栏
			// 是不透明的（Opacity=1，IsTransparent=false），于是每 tick 都跳过
			// 页码刷新，只有点缩略图菜单触发 UpdatePageIndex 才更新页码/总页数。
			// 去掉 IsTransparent 条件，放映中始终刷新。
			if (PptOperator.Instance.IsShowing)
			{
				UpdatePageIndex();
			}
			if (!_isAnalyzing)
			{
				bool pptShowingState = WindowStateHelper.GetPptShowingState(this);
				Opacity = (pptShowingState ? 1 : 0);
			}
		}

		private void UpdateSlideListBoxIndex(int index)
		{
			// 模拟放映没有真实缩略图，跳过列表选中逻辑。
			if (DebugMode.IsEnabled)
			{
				return;
			}
			CancelSubscribeSelectionChangedEvent();
			int num = index - 1;
			if (LeftSlideListBox.SelectedIndex != num)
			{
				LeftSlideListBox.SelectedIndex = num;
				LeftSlideListBox.ScrollIntoView(LeftSlideListBox.SelectedItem);
				PptAnalyzer.CurrentShowPosition = index;
			}
			if (RightSlideListBox.SelectedIndex != num)
			{
				RightSlideListBox.SelectedIndex = num;
				RightSlideListBox.ScrollIntoView(RightSlideListBox.SelectedItem);
			}
			SubscribeSelectionChangedEvent();
		}

		/// <summary>
		/// 缩略图面板打开/关闭时的焦点归属：自实现笔/橡皮模式必须留在工具栏，
		/// 否则 PPT 前台后会把缩略图上的上下滑动识别成原生翻页。
		/// </summary>
		private void RestorePptOrAnnotationFocus(bool toolPanelOpen = false)
		{
			// 缩略图面板与板中板/批注面板一致：打开期间工具栏自己持有焦点，
			// 鼠标模式也不能把 PPT 放到前台，否则面板上的滑动会被它当原生翻页。
			if (toolPanelOpen ||
				(UserConfigManager.Load().UseSelfAnnotation &&
				 AnnotationController.CurrentMode != AnnotationController.Mode.Mouse))
			{
				AnnotationController.KeepToolbarFocus();
				return;
			}
			// 演示程序此刻在用它自己的另一个窗口（模态对话框 / 编辑器），
			// 例如 WPS 结束放映时弹的「是否保留笔迹」。此时不要把焦点抢回放映窗口，
			// 否则两边互相顶，表现为两个窗口来回闪烁。
			if (WindowStateHelper.IsPresentationUsingOtherWindow(PptOperator.Instance.SlideShowWindowIntPtr))
			{
				return;
			}
			WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
		}

		private void UpdateGestureAndMouseLineTrackState()
		{
			// 设置窗口打开期间：全屏半透明遮罩下用户仍可能左右滑动，必须持续停掉手势，
			// 否则横滑被识别成翻页（无论自身 Gesture 还是 PowerPoint 原生手势）。
			// 不再因 IsTransparent（Opacity 归零）停掉 MouseHelper：右键恢复工具栏
			// 也依赖它的全局轮询，若在工具栏刚消失时停掉就永远收不到恢复事件。
			// 放映结束时 ShowEnd() 会显式 Stop()，这里只管放映中的手势抑制。
			if (ViewHelper.SettingsWindowOpen || ViewHelper.MainWindow.IsLeftSlideManagerViewShowed || ViewHelper.MainWindow.IsRightSlideManagerViewShowed || ViewHelper.BottomArea.IsNeedStopMouseLineTrack)
			{
				MouseHelper.Instance.Stop();
			}
			else
			{
				MouseHelper.Instance.Start();
			}
		}

		public void HiddenWindow()
		{
			Width = 1.0;
			Height = 1.0;
			WindowStateHelper.PreWindowRect.Bottom = 1;
			DispatcherTask.Start(100.0, Hide);
		}

		private void AnalyzePpt()
		{
			// 【统一逻辑】无论独立透明窗口还是旧 alpha 方案，缩略图都走同一条路径：
			// 每场放映全量重建（编辑后刷新），但导出延迟到后台线程，放映头几秒不碰 COM。
			// UI 线程只建占位图列表 + 立即显示工具栏，后台导出一页就回 UI 替换一页。
			//
			// 不再做：FindAlreadyAnalyzedFiles（900MB 全文件 SHA，UI 线程同步、结果被丢弃）、
			// LoadingScreen + PushFrame（嵌套消息循环阻塞工具栏显示）、按缓存复用旧图。
			if (!DebugMode.IsEnabled)
			{
				try { PptAnalyzer.ResetForNewShow(PptOperator.Instance.PptFilePath); }
				catch (Exception ex) { Log.WriteError("AnalyzePpt ResetForNewShow: " + ex.Message); }
			}
			if (DebugMode.IsEnabled)
			{
				// 没有真实 PPT 文件可供导出缩略图，跳过分析直接进入放映态。
				_isAnalyzing = false;
				DoAfterAnalyzePpt();
				return;
			}
			if (_isAnalyzing)
			{
				return;
			}
			_isAnalyzing = true;
			SyntacticSugar.TryCatchAction(() =>
			{
				string pptFilePath = PptOperator.Instance.PptFilePath;

				// 用空路径列表建列表：CreateSlideItem 对 null 路径只记占位图、不解码，
				// 后台导出完成后 UpdateListBoxItem 会把对应页替换为真实缩略图。
				int total = PptOperator.Instance.SlidesCount;
				var placeholders = new List<string>();
				for (int i = 0; i < total; i++)
				{
					placeholders.Add(null);
				}
				SetListBoxItem(placeholders);
				DoAfterAnalyzePpt();
				// 启动后台全量导出（延迟 3s 避开放映启动的 COM 高峰，当前页优先）。
				// 放映开始不再自动全量导出缩略图：196 页逐页 Slide.Export 会持续占住
				// PowerPoint 主线程，导致放映窗口失去键盘焦点、翻页笔/键盘翻页失效。
				// 改为打开缩略图面板时才强制全量导出（见 ShowLeft/RightSlideManagerView_OnCompleted）。
				_prePptFilePath = pptFilePath;
			});
		}

		private void ShowEnd()
		{
			// 【假 ShowEnd 主防线】ROT/WinEvent/COMPlus 通道下右键菜单弹出瞬间，
			// 驱动会误投递 ShowEnd（日志已证实：RightDown→ShowEnd→ShowBegin 同一秒）。
			// 放映其实没结束。若此时执行完整清理，会 Opacity=0、停掉 UpdateTimer 和
			// MouseHelper（焦点/右键恢复链路全断）、切回鼠标模式、清笔迹——
			// 表现就是「右键后工具栏/批注立即消失、焦点丢失、笔迹被清」。
			// 直接跳过整个 ShowEnd；紧接着的 ShowBegin 会恢复一切。
			if (AnnotationController.IsContextMenuShowEnd())
			{
				return;
			}
			SyntacticSugar.TryCatchAction(() =>
			{
			SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
			{
				// 经过 BeginInvoke 延迟后菜单可能已关闭，这里再判一次，
				// 避免「投递时不是假事件、执行时已是」的时序漏洞。
				if (AnnotationController.IsContextMenuShowEnd())
				{
					return;
				}
				// 【过期 ShowEnd 守卫】ShowEnd 的清理是 BeginInvoke 延迟执行的。
				// 切换批注方式/驱动抖动时会出现 ShowEnd → ShowBegin 同一秒连续触发：
				// ShowEnd 投递的清理还没执行，ShowBegin 已把 IsShowing 恢复成 true。
				// 此时若仍执行清理，会在放映进行中把 Opacity 设 0、停掉 UpdateTimer/
				// MouseHelper、清笔迹 —— 工具栏消失且重新放映也不恢复（定时器已停）。
				// 真 ShowEnd 时驱动已把 IsShowing 置 false，所以这里为 true 必是过期回调。
				if (PptOperator.Instance != null && PptOperator.Instance.IsShowing)
				{
					return;
				}
				// 结束放映：立即退订缩略图切页事件。放映外的任何列表清空/重建
				// 都不会触发 GotoSlide；下一场放映在 DoAfterAnalyzePpt 里重新订阅。
				_slideListReady = false;
				CancelSubscribeSelectionChangedEvent();
				// 放映结束也回到展开态，下一场放映直接显示完整工具栏。
				ResetToolbarCollapsedState();
					// 放映窗口即将销毁：先解除 Owner，避免系统连带销毁本窗口（下次放映还要复用）。
					WindowStateHelper.DetachFromPpt(this);
					if (ConfigHelper.Instance.IsNeedStart() || !IsTransparent)
					{
						Opacity = 0.0;
						UpdateTimer.Stop();
						MouseHelper.Instance.Stop();
						ViewHelper.BottomArea.UpdateButtonState(PpSlideShowPointerType.ppSlideShowPointerNone);
						ViewHelper.InnerBoardWindow.HiddenAndClearInkCanvas();
						// 放映结束：只隐藏批注层（下次放映开始时按配置重新显示）。
						AnnotationController.Hide();
						PlayHiddenLeftSlideManagerViewStoryboard();
						PlayHiddenRightSlideManagerViewStoryboard();
						_releaseTimer.Stop();
						_releaseTimer.Start();
						IsExiting = false;
						Task.Factory.StartNew(() =>
						{
							McuService.OpenAndroidPen();
						});
						FridayReporter.ReportEventImmediately(EventID.PptShowEnd);
					}
					// 放映结束：笔色 / 粗细 / 模式 / 弹窗 / 滑杆全部复位，含板中板自己的 Board。
					// 顺序：先复位注解控制器真值源，再让工具栏与板中板按新真值同步；
					// 最后统一切回「鼠标」——HiddenAndClearInkCanvas() 会经板中板
					// OnInnerBoardShowingChanged(false) 恢复 _modeBeforeInnerBoard（可能是笔），
					// 若不覆盖，下次放映 SetEnabled() 会把 Board 切回笔，出现
					// 「工具栏显示鼠标、实际是笔」的不一致。
					AnnotationController.ResetPenSettings();
					ViewHelper.BottomArea?.ResetPenSettings();
					ViewHelper.ResetInnerBoardPenSettingsIfCreated();
					AnnotationController.ResetModeToMouse();
				});
			});
		}

		private void ResetPreWindowRect()
		{
			WindowStateHelper.PreWindowRect = new WindowRect
			{
				Left = (int)Left,
				Top = (int)Top,
				Right = (int)(Left + Width),
				Bottom = (int)(Top + Height)
			};
		}

		private void AdjustFontSizeAndStyle()
		{
			double fontSize = 13.0;
			string key = "Style.ListBox1440";
			if (Width > 3800.0)
			{
				fontSize = ((PptOperator.Instance.SlidesCount >= 100) ? 20 : 30);
				key = "Style.ListBox3800";
			}
			if (Width > 1440.0 && Width <= 3800.0)
			{
				fontSize = ((PptOperator.Instance.SlidesCount >= 100) ? 11 : 13);
				key = "Style.ListBox1440";
			}
			if (Width > 0.0 && Width <= 1400.0)
			{
				fontSize = ((PptOperator.Instance.SlidesCount >= 100) ? 7 : 9);
				key = "Style.ListBox0";
			}
			ViewHelper.LeftArea.LeftSlideIndexTextBlock.FontSize = fontSize;
			ViewHelper.RightArea.RightSlideIndexTextBlock.FontSize = fontSize;
			ViewHelper.LeftBottomArea.LeftSlideIndexTextBlock.FontSize = fontSize;
			ViewHelper.RightBottomArea.RightSlideIndexTextBlock.FontSize = fontSize;
			LeftSlideListBox.Style = Resources[key] as Style;
			RightSlideListBox.Style = Resources[key] as Style;
		}

		private void DoAfterAnalyzePpt()
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				// 缩略图列表已重建完成、初始化到位——此刻才订阅切页事件。
				// 放映开始前的所有程序化选中（SetListBoxItem/UpdateSlideListBoxIndex）
				// 因事件未订阅，不会触发 GotoSlide 让 PPT 自动翻页/播放动画。
				// 新一场放映：抑制计数归零（上一场 ShowEnd 的 Cancel 可能留下未配对的 depth，
				// 不归零会让这一场点缩略图永远不切页）。此时列表全新，正适合重新计数。
				_suppressDepth = 0;
				_slideListReady = true;
				SubscribeSelectionChangedEvent();
				UpdateTimer.Start();
				_isAnalyzing = false;
				MouseHelper.Instance.Start();
				PlayHiddenLeftCenterButtonGridStoryboard();
				PlayHiddenRightCenterButtonGridStoryboard();
				FridayReporter.ReportEventImmediately(EventID.PptShowBegin);
				// 模拟放映时保持主窗口键盘焦点（ESC / 方向键翻页）。
				// 【自实现批注不能抢焦点给 PPT】缩略图分析完成（约1秒后）会走到这里。
				// 自实现批注下翻页键由 MainWindow_KeyDown 转发 COM，焦点必须留在工具栏
				// （鼠标/笔模式都一样，与 RestoreFocusAfterSettings 一致）。若在这里把
				// 焦点抢回 PPT，翻页笔 PgDn 会发到 PPT 前台、又不走我们的转发 → 失效 +
				// 模态阻塞提示音，用户表现为「刚显示能翻页、约1秒后不行，点一下工具栏
				// 才恢复」。只有 COM 批注模式才需要把焦点还给 PPT 走原生翻页。
				if (!DebugMode.IsEnabled &&
					!WindowStateHelper.IsPresentationUsingOtherWindow(PptOperator.Instance.SlideShowWindowIntPtr))
				{
					WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
				}
			});
		}

		private void CancelSubscribeSelectionChangedEvent()
		{
			LeftSlideListBox.SelectionChanged -= SlideListBox_SelectionChanged;
			RightSlideListBox.SelectionChanged -= SlideListBox_SelectionChanged;
			_slideListSelectionSubscribed = false;
			_suppressDepth++;
		}

		private void SubscribeSelectionChangedEvent()
		{
			// 只有放映初始化完成、缩略图列表稳定后才真正订阅切页事件。
			// 初始化期间的 Cancel/Subscribe 配对不订阅 handler，但【仍然要排抑制递减回调】
			// ——否则 Cancel 的 depth++ 无人配对，抑制会永久残留，点缩略图再也不切页。
			if (!_slideListSelectionSubscribed && _slideListReady)
			{
				LeftSlideListBox.SelectionChanged += SlideListBox_SelectionChanged;
				RightSlideListBox.SelectionChanged += SlideListBox_SelectionChanged;
				_slideListSelectionSubscribed = true;
			}
			// 每次 Subscribe 都配对一次 Cancel 的 depth++，延后到 Dispatcher 空闲递减：
			// WPF 的 SelectionChanged 经 Dispatcher 异步排队，立即清会让排队的事件漏过去
			// 被当成用户点击 → GotoSlide 自动翻页。计数器保证交错配对不提前放行。
			SyntacticSugar.CurrentDispatcherBeginInvoke(
				System.Windows.Threading.DispatcherPriority.Background,
				() => { if (_suppressDepth > 0) _suppressDepth--; });
		}

		private void SetLeftRightOpacity()
		{
			ViewHelper.LeftArea.Opacity = 1.0;
			ViewHelper.RightArea.Opacity = 1.0;
			ViewHelper.LeftArea.IsHitTestVisible = true;
			ViewHelper.RightArea.IsHitTestVisible = true;
			ViewHelper.LeftBottomArea.Opacity = 1.0;
			ViewHelper.RightBottomArea.Opacity = 1.0;
			ViewHelper.LeftBottomArea.IsHitTestVisible = true;
			ViewHelper.RightBottomArea.IsHitTestVisible = true;
		}

		private void SetPageIndex(int index)
		{
			if (index <= 0)
			{
				index = 1;
			}
			if (PptOperator.Instance.ShowRangeType == PpSlideShowRangeType.ppShowSlideRange)
			{
				index += PptOperator.Instance.StartingSlide - 1;
			}
			string text = ((PptOperator.Instance.ShowRangeType == PpSlideShowRangeType.ppShowNamedSlideShow) ? $"{index}" : $"{index}/{PptOperator.Instance.SlidesCount}");
			ViewHelper.LeftArea.LeftSlideIndexTextBlock.Text = text;
			ViewHelper.RightArea.RightSlideIndexTextBlock.Text = text;
			ViewHelper.LeftBottomArea.LeftSlideIndexTextBlock.Text = text;
			ViewHelper.RightBottomArea.RightSlideIndexTextBlock.Text = text;
		}

		private void InitListBoxItem()
		{
			int total = PptOperator.Instance.SlidesCount;
			if (total <= 0)
			{
				return;
			}
			string[] array = new string[total];
			foreach (KeyValuePair<int, string> item in PptAnalyzer.AnalyzedIndexAndThumbnailFilePathDictionary)
			{
				// 字典里可能残留上一场放映（页数更多）的页码，或自定义放映范围的页号，
				// 直接 array[item.Key-1] 会越界（IndexOutOfRangeException）。跳过超出范围的项。
				int position = item.Key - 1;
				if (position < 0 || position >= total)
				{
					continue;
				}
				array[position] = item.Value;
			}
			SetListBoxItem(array.ToList());
		}

		private void SetListBoxItem(List<string> files)
		{
			if (files == null || !files.Any())
			{
				return;
			}
			CancelSubscribeSelectionChangedEvent();
			SlideItems = new ObservableCollection<SlideItem>();
			if (PptOperator.Instance.ShowRangeType == PpSlideShowRangeType.ppShowAll)
			{
				int num = 1;
				foreach (string file in files)
				{
					CreateSlideItem(num++, file);
				}
			}
			if (PptOperator.Instance.ShowRangeType == PpSlideShowRangeType.ppShowSlideRange)
			{
				for (int i = PptOperator.Instance.StartingSlide; i <= PptOperator.Instance.EndingSlide; i++)
				{
					CreateSlideItem(i, files[i - 1]);
				}
			}
			SubscribeSelectionChangedEvent();
		}

		/// <summary>
		/// 增量更新已导出页的缩略图路径。
		///
		/// 只更新路径，**不**在这里解码位图：导出过程每 5 页就会调一次，
		/// 几百页的 PPT 会在这里被反复批量解码，把 UI 线程堵住（工具栏卡顿）。
		/// 位图交给按需加载（EnsureBitmapLoaded）——显示到哪页才解哪页。
		/// </summary>
		public void UpdateListBoxItem(List<string> files)
		{
			if (SlideItems == null || files == null)
			{
				return;
			}
			for (int i = 0; i < SlideItems.Count && i < files.Count; i++)
			{
				if (files[i] == null)
				{
					continue;
				}
				SlideItem item = SlideItems[i];
				if (item.ThumbnailPath != files[i])
				{
					// 路径变了（换了文件）→ 旧的位图作废，等按需重新解码。
					item.ThumbnailPath = files[i];
					item.BitmapImage = null;
					item.IsPptThumbnail = "False";
				}
			}
			// 把当前可见/选中的页解出来，但严格按每 tick 8 张节流（防 UI 卡顿的刻意设计）。
			// 后台全量导出是逐页回调的：面板打开时每导出一页都会走到这里补解码一批，
			// 因此面板会持续即时刷新（约每页 8 张的节奏），无需一次性解码全部。
			EnsureVisibleThumbnailsLoaded();
		}

		/// <summary>
		/// 载入缩略图位图已移到 SlideItem.EnsureBitmapLoaded（按需解码）。
		/// 这里保留一份给「释放内存」等特殊场景复用。
		/// </summary>
		private static BitmapImage LoadThumbnailBitmap(string filePath)
		{
			try
			{
				BitmapImage bitmap = new BitmapImage();
				bitmap.BeginInit();
				// OnLoad：解码一次并缓存，之后渲染直接复用（OnDemand 每次重绘都重解码）。
				bitmap.CacheOption = BitmapCacheOption.OnLoad;
				bitmap.UriSource = new Uri(filePath);
				bitmap.EndInit();
				bitmap.Freeze();
				return bitmap;
			}
			catch
			{
				return null;
			}
		}

		private void CreateSlideItem(int index, string filePath)
		{
			bool flag = !string.IsNullOrEmpty(filePath);
			// **不**在这里解码位图：只记路径，等这一项真的要显示时才解。
			//
			// 之前是建列表时就对每一页 new BitmapImage(OnLoad)：
			// 几百页的 PPT 会在 UI 线程上一次性解码几百张图（每张 960×540），
			// 把消息循环堵住几百毫秒到几秒，表现为「打开页数多的 PPT，工具栏卡顿」。
			// 缩略图导出的主路径（ExportThumbnail）不依赖这些位图，
			// 只有真正显示出来的那几页才需要解码。
			SlideItem item = new SlideItem
			{
				Index = index,
				IsPptThumbnail = flag.ToString(),
				ThumbnailPath = flag ? filePath : null,
				BitmapImage = null
			};
			SlideItems.Add(item);
		}

		/// <summary>
		/// 按需加载当前可见/选中项的缩略图位图。
		///
		/// 列表项被滚动进可视区域或被选中时才解码，避免一次性解码全部页。
		/// </summary>
		private void EnsureVisibleThumbnailsLoaded()
		{
			if (SlideItems == null || SlideItems.Count == 0)
			{
				return;
			}
			try
			{
				// 左右两个列表共享同一个 SlideItems 集合，但滚动位置各自独立。
				// 必须先收集「两个列表中任一可视」的索引并集，再统一加载/释放，
				// 否则一个列表释放、另一个列表加载同一个 SlideItem 会互相打架。
				HashSet<int> visible = new HashSet<int>();
				CollectVisibleIndexes(LeftSlideListBox, visible);
				CollectVisibleIndexes(RightSlideListBox, visible);
				// 选中项也算可视（即使滚出视口，当前页缩略图应保留）。
				AddSelectedIndex(LeftSlideListBox, visible);
				AddSelectedIndex(RightSlideListBox, visible);

				int remaining = MaxThumbnailDecodePerTick;
				int missingPage = 0;
				for (int index = 0; index < SlideItems.Count; index++)
				{
					SlideItem item = SlideItems[index];
					if (item == null)
					{
						continue;
					}
					if (!visible.Contains(index))
					{
						// 两个列表都看不到 → 释放位图，回到占位图（省内存）。
						if (item.BitmapImage != null)
						{
							item.BitmapImage = null;
							item.IsPptThumbnail = "False";
						}
						continue;
					}
					// 可视区内：解码（受每轮上限约束，避免一帧内解码太多）。
					if (item.BitmapImage == null && remaining > 0 &&
						!string.IsNullOrEmpty(item.ThumbnailPath))
					{
						item.EnsureBitmapLoaded();
						remaining--;
					}
					// 可视区内但缩略图还没导出（路径为空）→ 记下页码，循环后补导。
					if (string.IsNullOrEmpty(item.ThumbnailPath) && missingPage == 0)
					{
						missingPage = index + 1;
					}
				}
				// 滚动到新区域时补导这一批（后台线程；内部防重入+避开二维码分享）。
				if (missingPage > 0)
				{
					PptAnalyzer.EnsureThumbnailsInRange(missingPage, 8);
				}
			}
			catch
			{
				// 解码失败不影响其它功能。
			}
		}

		/// <summary>收集指定列表中当前可视（含上下缓冲）的项索引。</summary>
		private void CollectVisibleIndexes(ListBox listBox, HashSet<int> visible)
		{
			if (listBox == null || listBox.Items == null)
			{
				return;
			}
			double viewportHeight = listBox.ActualHeight > 0.0 ? listBox.ActualHeight : listBox.Height;
			int count = listBox.Items.Count;
			for (int index = 0; index < count; index++)
			{
				DependencyObject container = listBox.ItemContainerGenerator.ContainerFromIndex(index);
				FrameworkElement element = container as FrameworkElement;
				if (element == null)
				{
					continue;
				}
				bool isVisible = true;
				if (viewportHeight > 0.0)
				{
					try
					{
						GeneralTransform transform = element.TransformToAncestor(listBox);
						System.Windows.Point center = transform.Transform(
							new System.Windows.Point(element.ActualWidth / 2.0, element.ActualHeight / 2.0));
						isVisible = center.Y >= -ThumbnailViewportBuffer &&
							center.Y <= viewportHeight + ThumbnailViewportBuffer;
					}
					catch
					{
						isVisible = true;
					}
				}
				if (isVisible)
				{
					visible.Add(index);
				}
			}
		}

		private void AddSelectedIndex(ListBox listBox, HashSet<int> visible)
		{
			if (listBox == null || listBox.SelectedIndex < 0)
			{
				return;
			}
			visible.Add(listBox.SelectedIndex);
		}

		private void EnsureSelectedThumbnailLoaded(ListBox listBox)
		{
			if (listBox == null)
			{
				return;
			}
			int selected = listBox.SelectedIndex;
			if (selected < 0 || SlideItems == null || selected >= SlideItems.Count)
			{
				return;
			}
			SlideItems[selected].EnsureBitmapLoaded();
		}

		/// <summary>
		/// 每轮定时器最多解码的缩略图数量（避免一帧内解码太多堵住 UI 线程）。
		/// 300ms 一轮，8 张/轮。
		/// </summary>
		private const int MaxThumbnailDecodePerTick = 8;

		/// <summary>
		/// 可视区外缓冲：提前解码视口上下各一屏的项，滚动时不闪占位图。
		/// 单位是 ListBox 的 DIP 高度。
		/// </summary>
		private const double ThumbnailViewportBuffer = 150.0;


		private void UpdateTimerTick(object sender, EventArgs e)
		{
			if (IsExiting || !IsNeedUpdateTimer || !PptOperator.Instance.IsShowing)
			{
				return;
			}
			// 自实现批注下也必须维持工具栏的显隐与「浮在 PPT 放映窗口之上」：
			// 否则工具栏会被 PPT 盖住而「按钮整体消失」。批注层已合并进本窗口，
			// 不再需要跨窗口 SetWindowPos；且 UpdateButtonState() 在自实现批注时已跳过
			// Office COM（不会触发之前的「画第一笔卡死」），故定时器照常运行即可。
			SyntacticSugar.TryCatchAction(() =>
			{
				// PowerPoint 自己会在长时间不操作时隐藏指针。批注窗口附着后，
				// 指针在工具栏/设置界面上时 PPT 收不到移动消息，隐藏状态会一直保持；
				// 放映期间只补一次 ShowCursor(true)，不改 PPT 全局设置。
				CursorVisibilityHelper.EnsureVisible();
				// 缩略图按需解码：列表滚动后新进入可视区域的项在这里补解码。
				// 之前是建列表时一次性解码全部页（几百页 = UI 线程堵几百毫秒到几秒，
				// 表现为「打开页数多的 PPT，工具栏卡顿」）。
				EnsureVisibleThumbnailsLoaded();
				if (IsNeedUpdateTimer)
				{
					UpdateButtonState();
					if (IsNeedUpdateTimer)
					{
						UpdateWindowOpacity();
					UpdateGestureAndMouseLineTrackState();
					WindowStateHelper.UpdateWindowRect(this);
					// 事件驱动式层级：只在事件时机（放映开始/翻页/点击）重挂
					// 「放映 ← 批注 ← 工具栏」owner 链，不再每 tick 用 SetWindowPos
					// 抢 z 序 + 写批注窗口位置尺寸 —— 那两条链同 tick 互顶会闪。
					// 旧单窗口方案仍需维持工具栏 Owner（独立窗口模式下由 owner 链保证），
					// 但独立窗口模式下 z 序由 owner 链保证，不再调 KeepAboveOwner。
					// 例外：COM 批注（非自实现）模式下没有批注窗口当中间层，owner 链
					// 「放映←批注←工具栏」断掉，Close() 补的一次性 MakeAppAbovePpt 又被
					// ShowEnd 的 DetachFromPpt 清掉、重新放映 ApplyForegroundChain 因无
					// 批注窗口直接 return —— 此时必须每 tick 维持工具栏对放映窗口的
					// Owner，否则工具栏掉到放映窗口下面（表现为消失，含重新放映）。
					if (Opacity > 0.0 &&
						(!AnnotationBoard.UseIndependentBoardWindow ||
						 !UserConfigManager.Load().UseSelfAnnotation))
					{
						WindowStateHelper.MakeAppAbovePpt(this);
					}
					}
				}
			});
		}

		/// <summary>
		/// 弹窗（笔颜色盘 / 清屏滑杆）打开时点击其外部：只收起弹窗、不处理事件，
		/// 让这次鼠标按下继续路由到批注层 Board，实现「点窗口外的第一击即落笔 / 擦除」。
		/// 工具栏按钮交给各自 Click 处理开合，避免抢先关闭导致「再点一次又打开」。
		/// </summary>
		/// <summary>
		/// Office 原生批注模式的兜底：点击落在 PPT 放映窗口时本窗口收不到
		/// PreviewMouseDown，颜色盘无法靠路由事件收起。全局鼠标轮询不依赖窗口
		/// 消息路由，这里据此收起弹窗；仍排除弹窗与工具栏区域以免误触。
		/// 自实现批注由 PreviewMouseDown 的「落在 Board」判定处理，本方法不介入。
		/// </summary>
		/// <summary>
		/// PowerPoint 放映中右键弹出原生菜单后，菜单窗口会让附着的批注工具栏
		/// 掉到放映窗口后面（甚至把 Opacity 归零）。右键按下与抬起都做一次兜底：
		/// 立刻恢复显示态并重新维持 z 序，不必重新放映；正常放映时此处理器只做
		/// 幂等操作，不改变焦点，也不抢右键菜单。
		/// </summary>
		private void RightDownForPptContextMenu(object sender, MouseHelperEventArgs e)
		{
			_rightMenuOpen = true;
			AnnotationController.MarkContextMenuDown();
			// 右键菜单弹出期间完全不碰窗口：Show()/层级重挂/Topmost 翻转都会抢焦点，
			// 让刚弹出的菜单像被点到别处一样立刻消失。假 ShowEnd 已由 ShowEnd 入口
			// 守卫拦截，无需在这里补救；真正的层级恢复放到 RightUp（菜单关闭后）。
		}

		private void RightUpForPptContextMenu(object sender, MouseHelperEventArgs e)
		{
			_rightMenuOpen = false;
			// 菜单已关闭，此时恢复工具栏层级不会干扰菜单。
			RecoverToolbarAfterPptContextMenu(sender, e);
		}

		private void RecoverToolbarAfterPptContextMenu(object sender, MouseHelperEventArgs e)
		{
			if (!PptOperator.Instance.IsShowing)
			{
				return;
			}
			SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
			{
				SyntacticSugar.TryCatchAction(() =>
				{
					if (Opacity < 0.1)
					{
						Opacity = 1.0;
					}
					Show();
					// COM 批注模式下没有批注窗口，ApplyForegroundChain 会因
					// _annotationWindow==null 直接 return，右键菜单打乱的 z 序
					// 就永远不恢复（多次右键后工具栏消失）。按当前批注方式判断：
					// 自实现+独立窗口才重挂 owner 链；其余（含 COM）直接把
					// 工具栏附着放映窗口。
					if (UserConfigManager.Load().UseSelfAnnotation &&
						AnnotationBoard.UseIndependentBoardWindow)
					{
						AnnotationController.ApplyForegroundChain();
					}
					else
					{
						// COM 模式：右键菜单反复弹出/关闭会打乱工具栏 z 序。
						// MakeAppAbovePpt 有幂等分支（_attachedOwner 缓存命中就只
						// SetWindowPos 抢 z 序、不重设 owner），前几次能抢回来，
						// 但 owner 链没真正重建，多次右键后累积失效 → 工具栏消失。
						// 先清 owner 缓存再强制重挂，确保每次右键都真正恢复。
						WindowStateHelper.DetachFromPpt(this);
						WindowStateHelper.MakeAppAbovePpt(this);
					}
				});
			});
		}

		private void GlobalMouseDownForOfficeAnnotation(object sender, MouseHelperEventArgs e)
		{
			// 保留 MouseHelper.Down 订阅链路：实测证明这条订阅对右键恢复工具栏是必需的，
			// 移除会导致右键菜单后工具栏消失且重新放映也回不来。
			// 弹窗关闭不再在这里按坐标判定，改由弹窗宿主窗口的 Deactivated 事件统一处理。
			if (UserConfigManager.Load().UseSelfAnnotation)
			{
				return;
			}
		}

		private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
		{
			// 只有明确落在批注绘制层的按下才收起弹窗：这一击会继续路由到 Board，
			// 直接落第一笔 / 擦除。弹窗内空白、工具栏空白、主窗口空白、翻页区域
			// 一律不关，避免误触把刚打开的颜色盘 / 清屏滑杆关掉。
			if (!AnnotationController.IsPointerOnAnnotationBoard(e.OriginalSource as DependencyObject))
			{
				// 批注 Board 在笔 / 橡皮模式下会捕获鼠标与触控。若一次书写结束后捕获
				// 未被释放，后续点击工具栏 / 翻页按钮会被 Board 吞掉，表现为「画过一笔
				// 之后翻页按钮、翻页笔都不响应」。点击非绘制区时主动清掉残留捕获。
				if (Mouse.Captured != null)
				{
					Mouse.Capture(null);
				}
				if (Stylus.Captured != null)
				{
					Stylus.Capture(null);
				}
				return;
			}
			ViewHelper.BottomArea?.CloseToolPopups();
		}

		private void MainWindow_KeyDown(object sender, KeyEventArgs e)
		{
			// 翻页/退出键统一由 AnnotationController 转发；独立批注窗口拿到焦点时
			// 也调用同一个方法，避免「批注模式下键盘翻页失效」（见 HandleKeyDown）。
			AnnotationController.HandleKeyDown(e.Key);
		}

		private void SlideListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
		{
			// 程序化设置选中项时忽略：WPF 可能把 SelectionChanged 异步排队，
			// 在事件重新订阅后才送达，此时若执行 GotoSlide 会让 PPT
			// 在放映Toolbar加载时自动播放下一个动画（用户实测bug）。
			if (_suppressDepth > 0)
			{
				return;
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				ListBox listBox = sender as ListBox;
				if (listBox != null)
				{
					int num = listBox.SelectedIndex + 1;
					SetPageIndex(num);
					// 批注切页必须先于 GotoSlide：
					// GotoSlide 是 COM 调用，可能抛 RPC 异常；若排在它后面且被 TryCatchAction
					// 吞掉，ShowPage 永远不会执行 → 表现「PPT 切了但批注根本没切」。
					// 这里用独立的 TryCatchAction 保护，确保批注切页必定执行。
					if (AnnotationBoard.UseIndependentBoardWindow)
					{
						// 标记权威页码：随后 COM NextSlide 事件会消费它，避免用滞后的 COM 值覆盖。
						_thumbnailJumpPage = num;
						SyntacticSugar.TryCatchAction(() =>
						{
							Log.WriteDebug("独立窗口模式缩略图切批注页 page=" + num);
							AnnotationController.ShowPage(num);
						});
					}
					PptOperator.Instance.GotoSlide(num);
					// 选中的那一项立刻解码显示（其余项仍按需加载）。
					EnsureSelectedThumbnailLoaded(listBox);
					FridayReporter.ReportEventImmediately((listBox.Name == "LeftSlideListBox") ? EventID.LeftRegionThumbnailListBoxItem : EventID.RightRegionThumbnailListBoxItem);
				}
			});
		}

		private void ReleaseTimerTick(object sender, EventArgs e)
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				_releaseTimer.Stop();
				BitmapImage bitmapImage = new BitmapImage(new Uri(ReleaseMemoryImageHelper.GetImageFilePath()));
				if (SlideItems != null && SlideItems.Any())
				{
					foreach (SlideItem slideItem in SlideItems)
					{
						slideItem.BitmapImage = bitmapImage;
					}
				}
				CancelSubscribeSelectionChangedEvent();
				SlideItems = null;
				SubscribeSelectionChangedEvent();
				HiddenWindow();
				GarbageCollection.Collect();
			});
		}

		private void QrGrid_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
		{
			QrImage.Visibility = Visibility.Collapsed;
			QrGrid.Visibility = Visibility.Collapsed;
		}

		// ===== 诊断：真实键盘焦点 HWND（测完删除）=====
		[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
		private struct KpGuiThreadInfo
		{
			public int cbSize;
			public int flags;
			public IntPtr hwndActive;
			public IntPtr hwndFocus;
			public IntPtr hwndCapture;
			public IntPtr hwndMenuOwner;
			public IntPtr hwndMoveSize;
			public IntPtr hwndCaret;
			public System.Drawing.Rectangle rcCaret;
		}
		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern bool GetGUIThreadInfo(uint idThread, ref KpGuiThreadInfo lpgui);
		private static string KpFocusInfo()
		{
			try
			{
				IntPtr fg = WindowsApi.GetForegroundWindow();
				uint fgPid = 0;
				uint fgThread = GetWindowThreadProcessId(fg, out fgPid);
				KpGuiThreadInfo gi = new KpGuiThreadInfo();
				gi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(KpGuiThreadInfo));
				if (!GetGUIThreadInfo(fgThread, ref gi)) return "GetGUIThreadInfo-failed fgThread=" + fgThread;
				IntPtr show = PptOperator.Instance.SlideShowWindowIntPtr;
				uint focusPid = 0;
				GetWindowThreadProcessId(gi.hwndFocus, out focusPid);
				string proc = "";
				try { proc = Process.GetProcessById((int)focusPid).ProcessName; } catch { }
				return "fgPid=" + fgPid + " fgThread=" + fgThread + " hwndFocus=" + gi.hwndFocus + " focusPid=" + focusPid + " proc=" + proc + " show=" + show + " focusIsShow=" + (gi.hwndFocus == show);
			}
			catch (Exception ex) { return "err:" + ex.Message; }
		}

		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

		// 返回真实键盘焦点窗口句柄（用于判断 PPT 是否失去焦点）
		private static IntPtr KpGetFocusHwnd()
		{
			try
			{
				KpGuiThreadInfo gi = new KpGuiThreadInfo();
				gi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(KpGuiThreadInfo));
				if (!GetGUIThreadInfo(0, ref gi)) return new IntPtr(-1);
				return gi.hwndFocus;
			}
			catch { return new IntPtr(-1); }
		}

		private const int KpHookKeyboardLl = 13;
		private const int KpWmKeyDown = 0x0100;
		private const int KpVkPrior = 0x21;
		private const int KpVkNext = 0x22;
		private const int KpVkLeft = 0x25;
		private const int KpVkRight = 0x27;
		private delegate IntPtr KpKeyboardProc(int code, IntPtr wParam, IntPtr lParam);
		private KpKeyboardProc _kpProc;
		private IntPtr _kpHook = IntPtr.Zero;

		[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
		private static extern IntPtr SetWindowsHookEx(int idHook, KpKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
		[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
		private static extern bool UnhookWindowsHookEx(IntPtr hhk);
		[System.Runtime.InteropServices.DllImport("user32.dll")]
		private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
		[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
		private static extern IntPtr GetModuleHandle(string lpModuleName);

		private void KpInstallHook()
		{
			try
			{
				if (_kpHook != IntPtr.Zero) return;
				_kpProc = KpOnKeyboardEvent;
				_kpHook = SetWindowsHookEx(KpHookKeyboardLl, _kpProc, GetModuleHandle(null), 0);
				// 【防双翻】统一由本钩子接管翻页，禁用 WinEvent 自带键盘钩子的翻页响应。
				WinEventPptDriver.KeyboardPageTurnDisabled = true;
			}
			catch { }
		}

		private void KpUninstallHook()
		{
			try
			{
				if (_kpHook != IntPtr.Zero) { UnhookWindowsHookEx(_kpHook); _kpHook = IntPtr.Zero; _kpProc = null; }
				WinEventPptDriver.KeyboardPageTurnDisabled = false;
			}
			catch { }
		}

		private IntPtr KpOnKeyboardEvent(int code, IntPtr wParam, IntPtr lParam)
		{
			try
			{
				if (code >= 0 && wParam == (IntPtr)KpWmKeyDown)
				{
					int vk = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
					if (vk == KpVkNext || vk == KpVkPrior || vk == KpVkLeft || vk == KpVkRight)
					{
						// 【接管】焦点悬空时（FocusedElement==null，HandleKeyDown 不会触发），
						// 走和工具栏按钮相同的翻页路径。焦点在工具栏时放行，避免双翻。
						// 【必须异步投递】WH_KEYBOARD_LL 回调是"输入同步调用"，Windows 禁止在其中
						// 做 COM 跨进程调用（RPC_E_CANTCALLOUT_ININPUTSYNCCALL，被各通道 catch 静默吞掉）。
						// 用 Dispatcher.BeginInvoke 投递到正常消息循环，等回调返回后再调 NextPage。
						if (System.Windows.Input.Keyboard.FocusedElement == null)
						{
							System.Windows.Input.Key kpKey = vk == KpVkNext ? System.Windows.Input.Key.Next
								: vk == KpVkPrior ? System.Windows.Input.Key.Prior
								: vk == KpVkLeft ? System.Windows.Input.Key.Left
								: System.Windows.Input.Key.Right;
							SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
							{
								AnnotationController.HandleKeyDown(kpKey);
							});
						}
					}
				}
			}
			catch { }
			return CallNextHookEx(_kpHook, code, wParam, lParam);
		}

	}
}
