using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
	public partial class Magnifier : Window, IComponentConnector
	{
		private System.Windows.Point _mouseStartPoint;

		private System.Windows.Point _rectangleStartPoint;

		private double _magnifierBorderWidth;

		private double _magnifierBorderHeight;

		private bool _isMagnifierBorderMouseLeftButtonDown;

		private bool _isMagnifierRectangleMouseLeftButtonDown;

		private double _enlargementFactor = 2.0;

		private double _minEnlargementFactor = 1.0;

		private double _maxEnlargementFactor = 3.0;

		private static int _buttonBorderVerticalAlignmentMargin = 40;

		public Magnifier()
		{
			InitializeComponent();
			DataContext = this;
			Loaded += Magnifier_Loaded;
			Unloaded += Magnifier_Unloaded;
			// 不要订阅 SizeChanged / LocationChanged 去调 SetWindowRect：
			// 放大镜是全屏固定窗口，尺寸只在 InitializeMagnifierWindow 里确定一次即可。
			// 之前订阅它们配合 SetWindowPos 改尺寸，形成重入循环、不断 PostMessage(WM_SIZE)
			// 耗尽 USER 对象配额，抛过 0x80004005「配额不足」。
			PreviewKeyDown += Magnifier_PreviewKeyDown;
			CloseButton.Click += (object s, RoutedEventArgs e) =>
			{
				Close();
				FridayReporter.ReportEventImmediately(EventID.MagnifierExit);
			};
		}

		private void Magnifier_Loaded(object sender, RoutedEventArgs e)
		{
			SetMagnifierShapeToRectangle();
			InitializeMagnifierWindow();
			PptOperator.Instance.ShowEnd += Instance_ShowEnd;
			// 布局稳定后：重新居中取景框 + 重算按钮位置。
			// Loaded 时 RootGrid.ActualWidth/Height 常还是布局前默认值，导致按钮条被算到
			// 屏幕中间；拖动取景框后 LayoutUpdated 重算才归位。这里在后台优先级补一次定位。
			// 用无参 Action 的安全封装；之前用 DispatcherOperationCallback 又没传参数，
			// BeginInvoke 回调时抛 TargetParameterCountException「参数计数不匹配」导致程序崩溃。
			SyntacticSugar.CurrentDispatcherBeginInvoke(
				System.Windows.Threading.DispatcherPriority.Background,
				CenterRootGridAndButton);
		}

		/// <summary>把取景框居中到放映屏，并按其真实尺寸重算关灯/关闭按钮条位置。</summary>
		private void CenterRootGridAndButton()
		{
			// 用窗口自身的 DIP 尺寸居中（Canvas 坐标是 DIP）。
			// 不能用截图矩形：它是物理像素（进程 DPI 感知时），
			// 125% 缩放下会把取景框推到偏右下的位置。
			double windowWidth = ActualWidth > 0.0 ? ActualWidth : Width;
			double windowHeight = ActualHeight > 0.0 ? ActualHeight : Height;
			Canvas.SetLeft(RootGrid, (windowWidth - RootGrid.ActualWidth) / 2.0);
			Canvas.SetTop(RootGrid, (windowHeight - RootGrid.ActualHeight) / 2.0);
			UpdateMagnifierImageViewBox();
			AdjustButtonPosition(Canvas.GetLeft(RootGrid), Canvas.GetTop(RootGrid));
		}

		private void Magnifier_Unloaded(object sender, RoutedEventArgs e)
		{
			PptOperator.Instance.ShowEnd -= Instance_ShowEnd;
		}

		private void Instance_ShowEnd(object sender, EventArgs e)
		{
			SyntacticSugar.CurrentDispatcherBeginInvoke(Close);
		}

		/// <summary>
		/// 取虚拟桌面的**真实物理像素**矩形（用于 BitBlt 截图）。
		///
		/// 关键（诊断日志 [MagnifierDiag] 证实）：本进程是 **DPI 不感知**的
		/// （app.manifest 的 dpiAware 是原有逻辑，不能改），此时：
		///   - GetSystemMetrics(SM_CXSCREEN) 返回被系统**虚拟化**的值：
		///     1920x1080 @125% 只报 1536x864；
		///   - 但 BitBlt / CreateCompatibleBitmap 走 GDI，用的始终是**物理像素**。
		/// 于是拿 1536 去截物理屏幕，只截到左上 80%，位图再被拉伸铺满 1920
		/// → 页面被放大 125%（用户实测现象）。前几版改窗口尺寸都无效，错在这。
		///
		/// GetDeviceCaps(DESKTOPHORZRES/DESKTOPVERTRES) 返回整个虚拟桌面的
		/// **真实物理像素**，不受 DPI 虚拟化影响 → 用它截图才能一次截全、
		/// 且与窗口物理尺寸 1:1，不放大、无黑边。
		/// 原点仍用 GetSystemMetrics（单显示器下恒为 0,0；该 API 报的虚拟桌面
		/// 原点在 DPI 不感知时是逻辑值，但单屏场景无偏移，不影响）。
		/// </summary>
		// 最近一次取到的物理分辨率候选值，仅用于诊断日志对比各 API 是否一致。
		private int _snapshotDevCapWidth;
		private int _snapshotDevCapHeight;
		private int _snapshotMetricWidth;
		private int _snapshotMetricHeight;

		private Rectangle GetSnapshotBounds()
		{
			// 候选 A：GetDeviceCaps —— 真实物理像素，不受 DPI 虚拟化影响。
			int devCapWidth = 0;
			int devCapHeight = 0;
			IntPtr screenDc = WindowsApi.GetDC(IntPtr.Zero);
			if (screenDc != IntPtr.Zero)
			{
				try
				{
					devCapWidth = WindowsApi.GetDeviceCaps(screenDc, WindowsApi.DesktopHorzRes);
					devCapHeight = WindowsApi.GetDeviceCaps(screenDc, WindowsApi.DesktopVertRes);
				}
				finally
				{
					WindowsApi.ReleaseDC(IntPtr.Zero, screenDc);
				}
			}
			// 候选 B：GetSystemMetrics —— DPI 不感知时是被系统虚拟化的逻辑值
			//（如 1920x1080@125% 只报 1536x864）。
			int x = WindowsApi.GetSystemMetrics(WindowsApi.ScreenMetrics.SmXVirtualScreen);
			int y = WindowsApi.GetSystemMetrics(WindowsApi.ScreenMetrics.SmYVirtualScreen);
			int metricWidth = WindowsApi.GetSystemMetrics(WindowsApi.ScreenMetrics.SmCXVirtualScreen);
			int metricHeight = WindowsApi.GetSystemMetrics(WindowsApi.ScreenMetrics.SmCYVirtualScreen);

			_snapshotDevCapWidth = devCapWidth;
			_snapshotDevCapHeight = devCapHeight;
			_snapshotMetricWidth = metricWidth;
			_snapshotMetricHeight = metricHeight;

			// 【分分辨率处理，两地都有实机验证，别再统一口径】
			//
			// 4K（>=3800 DIP，希沃那台 3840×2160）：走**历史验证过的逻辑**
			//   —— 截图矩形直接用 SystemParameters.VirtualScreen*。
			//   原因：那台设备 DPI 虚拟化下 GetSystemMetrics/Screen.Bounds 会报虚胖的
			//   4800×2700，真实屏幕只有 3840；拿 4800 去 BitBlt 会抓到屏幕外 → 右下黑边
			//   （2026-11-20 诊断日志定位、2fe7dda 修复）。绝不能碰这条路径。
			//
			// <4K（如 1920×1080@125%）：用 DESKTOPHORZRES 的**真实物理像素**。
			//   原因：进程 DPI 不感知时 GetSystemMetrics 被虚拟化成 1536×864，
			//   但 BitBlt 按物理像素工作 → 只截了物理屏幕左上 80%，位图被拉伸放大 125%。
			//   DESKTOPHORZRES 按 MSDN 返回真实物理 1920×1080，一次截全、1:1 铺满。
			bool isFourK = IsFourKDisplay();
			int width;
			int height;
			if (isFourK)
			{
				width = (int)SystemParameters.VirtualScreenWidth;
				height = (int)SystemParameters.VirtualScreenHeight;
				if (width <= 0 || height <= 0)
				{
					width = devCapWidth;
					height = devCapHeight;
				}
			}
			else
			{
				width = devCapWidth > 0 ? devCapWidth : metricWidth;
				height = devCapHeight > 0 ? devCapHeight : metricHeight;
				if (width <= 0 || height <= 0)
				{
					System.Drawing.Size size = System.Windows.Forms.SystemInformation.PrimaryMonitorSize;
					width = size.Width;
					height = size.Height;
				}
			}
			// 原点：单显示器下虚拟桌面原点恒为 (0,0)；4K 路径与窗口同用 SystemParameters，
			// <4K 路径的物理原点与 DESKTOPHORZRES 坐标系一致。
			return new Rectangle(isFourK ? (int)SystemParameters.VirtualScreenLeft : x,
				isFourK ? (int)SystemParameters.VirtualScreenTop : y, width, height);
		}

		/// <summary>
		/// 是否 4K 及以上显示器。阈值 3800 与项目 Adaptive3800 工具栏档位一致：
		/// 3840×2160 走历史 SystemParameters 截图逻辑（希沃设备不能回归黑边），
		/// 1920×1080 等走 DESKTOPHORZRES 物理像素逻辑。
		/// </summary>
		private static bool IsFourKDisplay()
		{
			return SystemParameters.VirtualScreenWidth >= 3800 ||
				SystemParameters.VirtualScreenHeight >= 2200;
		}

		private void InitializeMagnifierWindow()
		{
			Rectangle snapshotBounds = GetSnapshotBounds();
			RootCanvasBackgroundImage.ImageSource = Snapshot.Take(snapshotBounds);
			MagnifierImage.ImageSource = RootCanvasBackgroundImage.ImageSource;
			SetWindowRect();
			// Loaded 里设置截图源之前算过一次 Viewbox（那时只能回退到 DpiFactor）。
			// 截图与窗口尺寸就位后按真实像素/DIP 比值再算一次，保证首次打开取景正确。
			UpdateMagnifierImageViewBox();
		}


		private void SetWindowRect()
		{
			WindowStartupLocation = WindowStartupLocation.Manual;
			// 窗口尺寸用 **DIP**，且唯一来源是 SystemParameters.VirtualScreen*。
			//
			// 为什么不用「截图物理像素 / DpiFactor」：本进程 DPI 不感知，
			// ScreenHelper.DpiFactor 恒为 1.0（诊断实测），而截图物理宽已是 1920，
			// 1920/1.0=1920 DIP → WPF 在 125% 下渲染成 2400 物理 → 溢出屏幕。
			//
			// SystemParameters.VirtualScreen* 是 WPF 自己的 DIP 值，两地都已验证：
			//   - 用户机 1920x1080@125%（DPI 不感知）：报 1536x864 DIP → 渲染成 1920x1080 物理，铺满；
			//   - 希沃 4K@100%（虚拟化虚胖）：报 3840x2160 DIP → 渲染成 3840x2160 物理，铺满、无黑边。
			// 这是 2026-11-20 诊断日志定下的口径（截图/铺屏都用 SystemParameters，
			// 绝不用 Screen.Bounds / TransformToDevice，否则黑边与配额崩溃回归）。
			Rectangle dipBounds = new Rectangle(
				(int)SystemParameters.VirtualScreenLeft,
				(int)SystemParameters.VirtualScreenTop,
				(int)SystemParameters.VirtualScreenWidth,
				(int)SystemParameters.VirtualScreenHeight);
			Left = dipBounds.Left;
			Top = dipBounds.Top;
			Width = dipBounds.Width;
			Height = dipBounds.Height;
			AdjustButtonBorderMargin();
			AdjustMagnifierBorder();
			LogMagnifierDiagnostics(GetSnapshotBounds(), dipBounds);
		}

		/// <summary>
		/// 输出放大镜的缩放诊断信息。
		///
		/// 缩放问题反复出现，最需要的是**实际数值**而不是推理：
		/// 这里把截图矩形、DPI 比例、位图像素数、窗口尺寸、以及
		/// 「位图像素数 ÷ 窗口 DIP」的比值全部打出来，
		/// 一眼就能看出是比例算错还是坐标空间用错。
		///
		/// 判定方法：
		///   - 正常（1:1 无拉伸）：像素宽 ÷ 窗口 DIP 宽 ≈ 1.25（125% 屏），
		///     且「位图像素宽 == 窗口 DIP 宽 × 比例」；
		///   - 若「像素宽 ÷ 窗口 DIP 宽」≈ 1.0，说明窗口按物理像素当 DIP 用了
		///     （就是 125% 被放大 125% 的那种情况）。
		/// </summary>
		private void LogMagnifierDiagnostics(Rectangle snapshotBounds, Rectangle dipBounds)
		{
			try
			{
				BitmapSource source = RootCanvasBackgroundImage.ImageSource as BitmapSource;
				int pixelWidth = source != null ? source.PixelWidth : 0;
				int pixelHeight = source != null ? source.PixelHeight : 0;
				double dpiFactor = GetDpiFactor();
				string message = string.Format(
					"Magnifier: is4K={0} snapshot={1}x{2} devCap={3}x{4} getSysMetrics={5}x{6} " +
					"dpiFactor={7:F4} dpiX={8} bitmap={9}x{10} windowDip={11:F1}x{12:F1} " +
					"pixelPerDip=({13:F4},{14:F4})",
					IsFourKDisplay(),
					snapshotBounds.Width, snapshotBounds.Height,
					_snapshotDevCapWidth, _snapshotDevCapHeight,
					_snapshotMetricWidth, _snapshotMetricHeight,
					dpiFactor, ScreenHelper.DpiX,
					pixelWidth, pixelHeight, dipBounds.Width, dipBounds.Height,
					dipBounds.Width > 0.0 ? pixelWidth / dipBounds.Width : 0.0,
					dipBounds.Height > 0.0 ? pixelHeight / dipBounds.Height : 0.0);
				// WriteDebug 是空实现（不落盘），诊断数值必须真正写进文件才能拿到，
				// 所以用 WriteError 通道落盘，并用 [MagnifierDiag] 前缀与其它错误区分。
				Log.WriteError("[MagnifierDiag] " + message);
			}
			catch (Exception ex)
			{
				Log.WriteError("Magnifier diagnostics failed: " + ex.Message);
			}
		}

		/// <summary>
		/// 物理像素 → DIP 的换算比例。
		///
		/// 优先用 ScreenHelper.DpiFactor（= SystemParameters.DpiX / 96），
		/// 与 WindowStateHelper.UpdateWindowRect 同一口径。
		/// 取不到（异常/为 0）时退回 1.0。
		/// </summary>
		private double GetDpiFactor()
		{
			try
			{
				double factor = ScreenHelper.DpiFactor;
				if (factor > 0.0)
				{
					return factor;
				}
			}
			catch
			{
				// 取不到时按 1:1 处理。
			}
			return 1.0;
		}

		/// <summary>
		/// 截图像素 → 窗口 DIP 的换算比例。用**实际**位图像素数 ÷ **实际**窗口 DIP 尺寸。
		///
		/// 这个比值与截图/窗口各自用哪套坐标无关：位图是按快照矩形截的，
		/// 窗口按 DIP 铺开，二者物理区域一一对应，比值即「每个 DIP 对应多少物理像素」。
		/// 取景框（Viewbox）用它把窗口 DIP 坐标换算成位图像素坐标。
		/// </summary>
		private double GetSnapshotScaleX()
		{
			BitmapSource source = RootCanvasBackgroundImage.ImageSource as BitmapSource;
			double dipWidth = ActualWidth > 0.0 ? ActualWidth : Width;
			if (source != null && source.PixelWidth > 0 && dipWidth > 0.0)
			{
				return (double)source.PixelWidth / dipWidth;
			}
			return ScreenHelper.DpiFactor;
		}

		private double GetSnapshotScaleY()
		{
			BitmapSource source = RootCanvasBackgroundImage.ImageSource as BitmapSource;
			double dipHeight = ActualHeight > 0.0 ? ActualHeight : Height;
			if (source != null && source.PixelHeight > 0 && dipHeight > 0.0)
			{
				return (double)source.PixelHeight / dipHeight;
			}
			return ScreenHelper.DpiFactor;
		}

		private void SetMagnifierShapeToRectangle()
		{
			MagnifierRectangle.RadiusX = 0.0;
			MagnifierRectangle.RadiusY = 0.0;
		}

		private void Magnifier_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
		{
			if (e.Key == Key.Escape)
			{
				Close();
			}
		}

		private void ChangeBackgroundImageCheckBox_OnClick(object sender, RoutedEventArgs e)
		{
			FridayReporter.ReportEventImmediately(EventID.MagnifierChangeTransparency);
			if (ChangeBackgroundImageCheckBox.IsChecked == true)
			{
				(Resources["HiddenBackgroundImageStoryboard"] as Storyboard)?.Begin();
				FridayReporter.ReportEventImmediately(EventID.MagnifierNonTransparentState);
			}
			else
			{
				(Resources["ShowBackgroundImageStoryboard"] as Storyboard)?.Begin();
				FridayReporter.ReportEventImmediately(EventID.MagnifierTransparentState);
			}
		}

		/// <summary>
		/// 事件是否落在底部「关灯 / 关闭」按钮组上。ButtonBorder 是 RootCanvas 的子元素，
		/// 而 RootCanvas 挂了取景框的拖动 handler（无条件 e.Handled + CaptureDevice）。
		/// 触控点击按钮时事件会冒泡到 RootCanvas，若被取景框 handler 拦截并把触摸/触控笔
		/// 捕获到 MagnifierRectangle，CheckBox 的点击状态就无法刷新——表现为点了「开灯」
		/// 后按钮仍显示选中，直到点按钮外才恢复。因此按钮区的事件必须放行给按钮自己处理。
		/// </summary>
		private bool IsOnButtonArea(DependencyObject source)
		{
			DependencyObject dep = source;
			while (dep != null)
			{
				if (ReferenceEquals(dep, ButtonBorder))
				{
					return true;
				}
				dep = VisualTreeHelper.GetParent(dep);
			}
			return false;
		}

		private void MagnifierRectangle_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
		{
			// 按钮区（关灯 / 关闭）交给按钮自己处理，不要拦截或抢捕获。
			if (IsOnButtonArea(e.OriginalSource as DependencyObject))
			{
				return;
			}
			e.Handled = true;
			MagnifierRectangle.CaptureDevice();
			_mouseStartPoint = e.GetPosition(this);
			_rectangleStartPoint.X = Canvas.GetLeft(RootGrid);
			_rectangleStartPoint.Y = Canvas.GetTop(RootGrid);
			_isMagnifierRectangleMouseLeftButtonDown = true;
			LayoutUpdated += Magnifier_LayoutUpdated;
		}

		private void MagnifierRectangle_OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
		{
			// 只有真正在拖动取景框时才处理；经过按钮区不影响拖动。
			if (!_isMagnifierRectangleMouseLeftButtonDown)
			{
				return;
			}
			e.Handled = true;
			Vector vector = e.GetPosition(this) - _mouseStartPoint;
			double left = _rectangleStartPoint.X + vector.X;
			double top = _rectangleStartPoint.Y + vector.Y;
			AdjustMagnifierPosition(ref left, ref top);
			Canvas.SetLeft(RootGrid, left);
			Canvas.SetTop(RootGrid, top);
			UpdateMagnifierImageViewBox();
		}

		private void MagnifierRectangle_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
		{
			// 未处于拖动状态时（例如只是点按钮），不要拦截，也不要释放捕获。
			if (!_isMagnifierRectangleMouseLeftButtonDown)
			{
				return;
			}
			e.Handled = true;
			_isMagnifierRectangleMouseLeftButtonDown = false;
			LayoutUpdated -= Magnifier_LayoutUpdated;
			MagnifierRectangle.ReleaseDeviceCapture();
			FridayReporter.ReportEventImmediately(EventID.MagnifierMove);
		}

		private void MagnifierBorder_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
		{
			e.Handled = true;
			(sender as Border)?.CaptureDevice();
			_magnifierBorderWidth = MagnifierBorder.ActualWidth;
			_magnifierBorderHeight = MagnifierBorder.ActualHeight;
			_rectangleStartPoint.X = Canvas.GetLeft(RootGrid);
			_rectangleStartPoint.Y = Canvas.GetTop(RootGrid);
			_mouseStartPoint = e.GetPosition(this);
			_isMagnifierBorderMouseLeftButtonDown = true;
			LayoutUpdated += Magnifier_LayoutUpdated;
		}

		private void MagnifierBorder_OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
		{
			e.Handled = true;
			if (!_isMagnifierBorderMouseLeftButtonDown)
			{
				return;
			}
			Border border = e.OriginalSource as Border;
			if (border == null)
			{
				return;
			}
			Vector vector = e.GetPosition(this) - _mouseStartPoint;
			switch (border.Name)
			{
			case "LeftTopThumbBorder":
				if (_magnifierBorderWidth - vector.X * 2.0 > MagnifierBorder.MinWidth && _magnifierBorderWidth - vector.X * 2.0 < MagnifierBorder.MaxWidth)
				{
					MagnifierBorder.Width = _magnifierBorderWidth - vector.X * 2.0;
					Canvas.SetLeft(RootGrid, _rectangleStartPoint.X + vector.X);
				}
				if (_magnifierBorderHeight - vector.Y * 2.0 > MagnifierBorder.MinHeight && _magnifierBorderHeight - vector.Y * 2.0 < MagnifierBorder.MaxHeight)
				{
					MagnifierBorder.Height = _magnifierBorderHeight - vector.Y * 2.0;
					Canvas.SetTop(RootGrid, _rectangleStartPoint.Y + vector.Y);
				}
				break;
			case "RightTopThumbBorder":
				if (_magnifierBorderWidth + vector.X * 2.0 > MagnifierBorder.MinWidth && _magnifierBorderWidth + vector.X * 2.0 < MagnifierBorder.MaxWidth)
				{
					MagnifierBorder.Width = _magnifierBorderWidth + vector.X * 2.0;
					Canvas.SetLeft(RootGrid, _rectangleStartPoint.X - vector.X);
				}
				if (_magnifierBorderHeight - vector.Y * 2.0 > MagnifierBorder.MinHeight && _magnifierBorderHeight - vector.Y * 2.0 < MagnifierBorder.MaxHeight)
				{
					MagnifierBorder.Height = _magnifierBorderHeight - vector.Y * 2.0;
					Canvas.SetTop(RootGrid, _rectangleStartPoint.Y + vector.Y);
				}
				break;
			case "LeftBottomThumbBorder":
				if (_magnifierBorderWidth - vector.X * 2.0 > MagnifierBorder.MinWidth && _magnifierBorderWidth - vector.X * 2.0 < MagnifierBorder.MaxWidth)
				{
					MagnifierBorder.Width = _magnifierBorderWidth - vector.X * 2.0;
					Canvas.SetLeft(RootGrid, _rectangleStartPoint.X + vector.X);
				}
				if (_magnifierBorderHeight + vector.Y * 2.0 > MagnifierBorder.MinHeight && _magnifierBorderHeight + vector.Y * 2.0 < MagnifierBorder.MaxHeight)
				{
					MagnifierBorder.Height = _magnifierBorderHeight + vector.Y * 2.0;
					Canvas.SetTop(RootGrid, _rectangleStartPoint.Y - vector.Y);
				}
				break;
			case "RightBottomThumbBorder":
				if (_magnifierBorderWidth + vector.X * 2.0 > MagnifierBorder.MinWidth && _magnifierBorderWidth + vector.X * 2.0 < MagnifierBorder.MaxWidth)
				{
					MagnifierBorder.Width = _magnifierBorderWidth + vector.X * 2.0;
					Canvas.SetLeft(RootGrid, _rectangleStartPoint.X - vector.X);
				}
				if (_magnifierBorderHeight + vector.Y * 2.0 > MagnifierBorder.MinHeight && _magnifierBorderHeight + vector.Y * 2.0 < MagnifierBorder.MaxHeight)
				{
					MagnifierBorder.Height = _magnifierBorderHeight + vector.Y * 2.0;
					Canvas.SetTop(RootGrid, _rectangleStartPoint.Y - vector.Y);
				}
				break;
			}
			AdjustButtonPosition(Canvas.GetLeft(RootGrid), Canvas.GetTop(RootGrid));
		}

		private void MagnifierBorder_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
		{
			e.Handled = true;
			_isMagnifierBorderMouseLeftButtonDown = false;
			LayoutUpdated -= Magnifier_LayoutUpdated;
			(sender as Border)?.ReleaseDeviceCapture();
			FridayReporter.ReportEventImmediately(EventID.MagnifierScaleFrame);
		}

		private void MagnifierRectangle_OnManipulationStarting(object sender, ManipulationStartingEventArgs e)
		{
			e.ManipulationContainer = RootCanvas;
			e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
			LayoutUpdated += Magnifier_LayoutUpdated;
		}

		private void MagnifierRectangle_OnManipulationDelta(object sender, ManipulationDeltaEventArgs e)
		{
			Enlarge(e.DeltaManipulation.Scale.X, e.DeltaManipulation.Translation.X, e.DeltaManipulation.Translation.Y);
		}

		private void MagnifierRectangle_OnManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
		{
			LayoutUpdated -= Magnifier_LayoutUpdated;
			FridayReporter.ReportEventImmediately(EventID.MagnifierScaleContent);
		}

		private void MagnifierRectangle_OnMouseWheel(object sender, MouseWheelEventArgs e)
		{
			double scaleX = 1.05;
			if (e.Delta < 0)
			{
				scaleX = 0.95;
			}
			Enlarge(scaleX, 0.0, 0.0);
		}

		private void Enlarge(double scaleX, double translationX, double translationY)
		{
			double num = _enlargementFactor * scaleX;
			if (!(num < _minEnlargementFactor) && !(num > _maxEnlargementFactor))
			{
				_enlargementFactor = num;
				UpdateMagnifierImageViewBox();
				if (!(Math.Abs(scaleX - 1.0) > 1E-07))
				{
					double left = Canvas.GetLeft(RootGrid) + translationX;
					double top = Canvas.GetTop(RootGrid) + translationY;
					AdjustMagnifierPosition(ref left, ref top);
					Canvas.SetLeft(RootGrid, left);
					Canvas.SetTop(RootGrid, top);
				}
			}
		}

		private void Magnifier_LayoutUpdated(object sender, EventArgs e)
		{
			UpdateMagnifierImageViewBox();
		}

		private void UpdateMagnifierImageViewBox()
		{
			double num = Canvas.GetLeft(RootGrid) + InnerMagnifierBorder.BorderThickness.Left;
			double num2 = Canvas.GetTop(RootGrid) + InnerMagnifierBorder.BorderThickness.Top;
			double num3 = MagnifierRectangle.ActualWidth - MagnifierRectangle.ActualWidth / _enlargementFactor;
			double num4 = MagnifierRectangle.ActualHeight - MagnifierRectangle.ActualHeight / _enlargementFactor;
			num += num3 / 2.0;
			num2 += num4 / 2.0;
			double num5 = num + MagnifierRectangle.ActualWidth / _enlargementFactor;
			double num6 = num2 + MagnifierRectangle.ActualHeight / _enlargementFactor;
			// 取景框坐标是窗口 DIP，Viewbox 用的是截图像素；用实际像素/DIP 比值换算，
			// 与窗口尺寸（SystemParameters DIP）保持同一坐标系，避免反射 DpiFactor 不一致。
			double scaleX = GetSnapshotScaleX();
			double scaleY = GetSnapshotScaleY();
			num *= scaleX;
			num2 *= scaleY;
			num5 *= scaleX;
			num6 *= scaleY;
			MagnifierImage.Viewbox = new Rect(new System.Windows.Point(num, num2), new System.Windows.Point(num5, num6));
		}

		private void AdjustMagnifierPosition(ref double left, ref double top)
		{
			double left2 = MagnifierBorder.Margin.Left;
			if (left < (0.0 - MagnifierBorder.ActualWidth) / 2.0 - left2)
			{
				left = (0.0 - MagnifierBorder.ActualWidth) / 2.0 - left2;
			}
			if (top < (0.0 - MagnifierBorder.ActualHeight) / 2.0 - left2)
			{
				top = (0.0 - MagnifierBorder.ActualHeight) / 2.0 - left2;
			}
			if (left > ActualWidth - MagnifierBorder.ActualWidth / 2.0 - left2)
			{
				left = ActualWidth - MagnifierBorder.ActualWidth / 2.0 - left2;
			}
			if (top > ActualHeight - MagnifierBorder.ActualHeight / 2.0 - left2)
			{
				top = ActualHeight - MagnifierBorder.ActualHeight / 2.0 - left2;
			}
			AdjustButtonPosition(left, top);
		}

		/// <summary>按钮条与放大镜可见矩形下边缘的填充间距（原来约 30px，改为 15px）。</summary>
		private const double ButtonRectGap = 15.0;

		/// <summary>
		/// 工具条贴在放大镜可见矩形下边缘外面、水平居中，两个按钮平分。
		/// 可见放大镜矩形就是 RootGrid（InnerMagnifierBorder / MagnifierRectangle 撑满它）；
		/// MagnifierBorder 带 Margin=-30，是缩放手柄层、比可见矩形大一圈，不能作定位基准
		/// ——否则它的 -30 会把间距抵消掉，改间距看不出效果。
		/// left/top 为 RootGrid 在 RootCanvas 中的位置，尺寸取 RootGrid 实际宽高。
		/// 工具条尺寸沿用原版固定值（不随矩形宽度拉伸），仅按分辨率分档。
		/// </summary>
		private void AdjustButtonPosition(double left, double top)
		{
			double rectWidth = RootGrid.ActualWidth > 0.0 ? RootGrid.ActualWidth : RootGrid.Width;
			double rectHeight = RootGrid.ActualHeight > 0.0 ? RootGrid.ActualHeight : RootGrid.Height;
			double buttonWidth = ButtonBorder.Width;
			// 水平居中于可见矩形；垂直贴在矩形下边缘外面（间距可控）。
			Canvas.SetLeft(ButtonBorder, left + (rectWidth - buttonWidth) / 2.0);
			Canvas.SetTop(ButtonBorder, top + rectHeight + ButtonRectGap);
		}

		private void AdjustButtonBorderMargin()
		{
			// 工具条尺寸按分辨率分档（沿用原版 100x52 / 80x44 / 200x104）。
			if (Height > 2100.0)
			{
				ButtonBorder.Width = 200;
				ButtonBorder.Height = 104;
			}
			if (Height > 770.0 && Height <= 2100.0)
			{
				ButtonBorder.Width = 100;
				ButtonBorder.Height = 52;
			}
			if (Height > 0.0 && Height <= 770.0)
			{
				ButtonBorder.Width = 80;
				ButtonBorder.Height = 44;
			}
			AdjustButtonPosition(Canvas.GetLeft(RootGrid), Canvas.GetTop(RootGrid));
		}

		private void AdjustMagnifierBorder()
		{
			double num = 450.0;
			if (Height > 2100.0)
			{
				num = 900.0;
			}
			if (Height > 770.0 && Height <= 2100.0)
			{
				num = 450.0;
			}
			if (Height > 0.0 && Height <= 770.0)
			{
				num = 300.0;
			}
			MagnifierBorder.Width = num;
			MagnifierBorder.Height = num;
			MagnifierBorder.MaxWidth = Width;
			MagnifierBorder.MaxHeight = Height;
		}

		public void Operate(System.Windows.Point point, double length)
		{
			double left = point.X;
			double top = point.Y;
			AdjustMagnifierPosition(ref left, ref top);
			RootGrid.Width = length;
			RootGrid.Height = length;
			Canvas.SetLeft(RootGrid, left);
			Canvas.SetTop(RootGrid, top);
			UpdateMagnifierImageViewBox();
		}

	}
}
