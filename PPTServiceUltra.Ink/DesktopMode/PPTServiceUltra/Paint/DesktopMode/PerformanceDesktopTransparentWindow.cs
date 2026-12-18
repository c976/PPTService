using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using PPTServiceUltra.Ink.Core.Windows.Controls;
using PPTServiceUltra.Ink.Core.Windows.Media;
using PPTServiceUltra.Ink.Core.Windows.Native;

namespace PPTServiceUltra.Paint.DesktopMode
{
	public class PerformanceDesktopTransparentWindow : SafeWindow
	{
		private struct STYLESTRUCT
		{
			public int styleOld;

			public int styleNew;
		}

		private readonly bool _dwmEnabled;

		private readonly IntPtr _hwnd;

		public PerformanceDesktopTransparentWindow()
		{
			// 必须在 EnsureHandle() 之前设置：ShowInTaskbar 在 .NET 4.x WPF 中
			// 只在窗口句柄创建前有效，之后赋值不会重建 HWND、任务栏图标不会消失。
			// 之前放在子类 / 构造末尾（句柄已建）都太晚，导致放映时任务栏出现图标。
			ShowInTaskbar = false;
			WindowStyle = WindowStyle.None;
			ResizeMode = ResizeMode.NoResize;
			WindowChrome.SetWindowChrome(this, new WindowChrome
			{
				GlassFrameThickness = WindowChrome.GlassFrameCompleteThickness,
				CaptionHeight = 0.0,
				CornerRadius = default(CornerRadius),
				ResizeBorderThickness = default(Thickness),
				UseAeroCaptionButtons = false
			});
			FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(Border));
			frameworkElementFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
			FrameworkElementFactory frameworkElementFactory2 = new FrameworkElementFactory(typeof(ContentPresenter));
			frameworkElementFactory2.SetValue(UIElement.ClipToBoundsProperty, true);
			frameworkElementFactory.AppendChild(frameworkElementFactory2);
			Template = new ControlTemplate
			{
				TargetType = typeof(Window),
				VisualTree = frameworkElementFactory
			};
			_dwmEnabled = Win32.Dwmapi.DwmIsCompositionEnabled();
			if (_dwmEnabled)
			{
				_hwnd = new WindowInteropHelper(this).EnsureHandle();
				Loaded += PerformanceDesktopTransparentWindow_Loaded;
				Background = Brushes.Transparent;
			}
			else
			{
				AllowsTransparency = true;
				Background = BrushCreator.GetOrCreate("#01000000");
				_hwnd = new WindowInteropHelper(this).EnsureHandle();
			}
		}

		private void PerformanceDesktopTransparentWindow_Loaded(object sender, RoutedEventArgs e)
		{
			((HwndSource)PresentationSource.FromVisual(this)).AddHook(delegate(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
			{
				if (msg == 124 && (long)wParam == -20)
				{
					STYLESTRUCT sTYLESTRUCT = (STYLESTRUCT)Marshal.PtrToStructure(lParam, typeof(STYLESTRUCT));
					sTYLESTRUCT.styleNew |= 524288;
					Marshal.StructureToPtr((object)sTYLESTRUCT, lParam, false);
					handled = true;
				}
				return IntPtr.Zero;
			});
		}

		public void SetTransparentHitThrough()
		{
			if (_dwmEnabled)
			{
				Win32.User32.SetWindowLongPtr(_hwnd, Win32.GetWindowLongFields.GWL_EXSTYLE, (IntPtr)(int)((long)Win32.User32.GetWindowLongPtr(_hwnd, Win32.GetWindowLongFields.GWL_EXSTYLE) | 0x20));
			}
			else
			{
				Background = Brushes.Transparent;
			}
		}

		public void SetTransparentNotHitThrough()
		{
			if (_dwmEnabled)
			{
				Win32.User32.SetWindowLongPtr(_hwnd, Win32.GetWindowLongFields.GWL_EXSTYLE, (IntPtr)(int)((long)Win32.User32.GetWindowLongPtr(_hwnd, Win32.GetWindowLongFields.GWL_EXSTYLE) & -33));
			}
			else
			{
				Background = BrushCreator.GetOrCreate("#01000000");
			}
		}
	}
}
