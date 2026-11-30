using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	/// <summary>
	/// 演示程序调用门面：自身不实现任何具体联动逻辑，按用户选择的调用方式把
	/// 属性 / 方法 / 事件转发给当前通道。两套通道彼此独立：
	/// - ComPptDriver：注册表 COM（GetActiveObject + 事件）。
	/// - RotPptDriver：ROT 枚举 + 后期绑定（兼容 COM 注册损坏 / WPS 多开）。
	/// - RotWindowPptDriver：ROT 窗口检测（只靠放映窗口识别）。
	/// - WinEventPptDriver：窗口事件检测（WinEvent + 键盘钩子）。
	/// "自动"模式优先 COM，绑定不到 Application 时回退到 ROT。
	/// </summary>
	public class PptOperator : IPptDriver
	{
		private readonly ComPptDriver _com = new ComPptDriver();
		private RotPptDriver _rot;
		private RotWindowPptDriver _rotWindow;
		private WinEventPptDriver _winEvent;
		private IPptDriver _active;
		private string _mode = UserConfig.InvokeModeAuto;
		private bool _initialized;
		private bool _switching;
		private DispatcherTimer _fallbackTimer;
		private DateTime _comBindDeadline;
		// 自动降级链中当前通道的观察截止时间；到点仍无放映才降级到下一通道。
		private DateTime _autoStageDeadline = DateTime.MinValue;
		// 上次看门狗轮询时是否检测到放映进程：进程「从无到有」时给 COM 一段新的
		// 绑定宽限期，避免开机很久后才开 PPT 时，8 秒旧 deadline 已过、COM 还没
		// 来得及绑定就被立刻误判失败切到 ROT。
		private bool _lastPptRunning;

		// WPS 放映窗口出现的时间：给兼容 COM 模式留出收到 ShowBegin 的机会，
		// 观察期内不因「COM 还没放映」就抢切 ROT。
		private DateTime _wpsShowWindowSince = DateTime.MinValue;

		// /debug 下完全不启动任何 COM/ROT 通道，只维持模拟放映状态。
		private int _debugPage = 1;
		private bool _debugShowing;

		public static PptOperator Instance { get; set; }

		private IPptDriver Active
		{
			get { return _active ?? _com; }
		}

		public event EventHandler ShowBegin;
		public event EventHandler ShowEnd;
		public event EventHandler NextSlide;

		public bool IsShowing
		{
			get { return DebugMode.IsEnabled ? _debugShowing : Active.IsShowing; }
			set
			{
				if (DebugMode.IsEnabled)
				{
					_debugShowing = value;
				}
				else
				{
					Active.IsShowing = value;
				}
			}
		}

		public IntPtr SlideShowWindowIntPtr
		{
			get { return Active.SlideShowWindowIntPtr; }
		}

		public int SlidesCount
		{
			get { return DebugMode.IsEnabled ? DebugMode.SlidesCount : Active.SlidesCount; }
		}

		public string PptFilePath
		{
			get { return DebugMode.IsEnabled ? "debug://simulated-slideshow" : Active.PptFilePath; }
		}

		public List<Slide> Slides
		{
			get { return Active.Slides; }
		}

		public Presentation Presentation { get; private set; }

		public PpSlideShowRangeType ShowRangeType
		{
			get { return DebugMode.IsEnabled ? PpSlideShowRangeType.ppShowAll : Active.ShowRangeType; }
		}

		public int StartingSlide
		{
			get { return DebugMode.IsEnabled ? 1 : Active.StartingSlide; }
		}

		public int EndingSlide
		{
			get { return DebugMode.IsEnabled ? DebugMode.SlidesCount : Active.EndingSlide; }
		}

		public PpSlideShowType? PptShowType
		{
			get { return DebugMode.IsEnabled ? PpSlideShowType.ppShowTypeSpeaker : Active.PptShowType; }
		}

		public int CurrentShowPosition
		{
			get { return DebugMode.IsEnabled ? _debugPage : Active.CurrentShowPosition; }
		}

		public Color PointerColor
		{
			get { return Active.PointerColor; }
			set { Active.PointerColor = value; }
		}

		public PpSlideShowPointerType PointerType
		{
			get { return Active.PointerType; }
			set { Active.PointerType = value; }
		}

		private void OnShowBegin(object sender, EventArgs e)
		{
			ShowBegin?.Invoke(this, e);
		}

		private void OnShowEnd(object sender, EventArgs e)
		{
			ShowEnd?.Invoke(this, e);

			// 自动模式：一场放映结束后把通道复位回 COM，让下一场（可能换了软件，
			// 如 WPS→Office）先尝试 COM。此前一旦因 WPS 切到 ROT 就永不回切，
			// 之后即使用 Office 也强制走 ROT，COM 再也不被尝试。
			// 只在「本次 ShowEnd 来自活动通道」时复位，忽略切换通道时 Stop() 触发的
			// ShowEnd，避免递归；只在未放映时切，动画/清理已由 ShowEnd 交给 UI。
			if (_mode == UserConfig.InvokeModeAuto && !_switching &&
				_active != null && ReferenceEquals(sender, _active) && !DebugMode.IsEnabled &&
				!IsShowing)
			{
				Log.WriteDebug("Auto mode: show ended on ROT, retry COM for next show.");
				SwitchChannel(UserConfig.InvokeModeCom);
			}
		}

		private void OnNextSlide(object sender, EventArgs e)
		{
			NextSlide?.Invoke(this, e);
		}

		private void Hook(IPptDriver driver)
		{
			driver.ShowBegin += OnShowBegin;
			driver.ShowEnd += OnShowEnd;
			driver.NextSlide += OnNextSlide;
		}

		private void Unhook(IPptDriver driver)
		{
			driver.ShowBegin -= OnShowBegin;
			driver.ShowEnd -= OnShowEnd;
			driver.NextSlide -= OnNextSlide;
		}

		/// <summary>按配置选择通道；重复调用时先停掉旧通道，避免两条通道同时驱动界面。</summary>
		public void ApplyInvokeMode(string mode)
		{
			string normalized = UserConfig.NormalizeInvokeMode(mode);
			if (_mode == normalized && _initialized)
			{
				return;
			}
			_mode = normalized;
			if (!_initialized || DebugMode.IsEnabled)
			{
				return;
			}
			// 放映中改调用方式不打断当前通道；配置已落盘，下一场放映/下次启动生效。
			if (IsShowing)
			{
				StopFallbackWatchdog();
				return;
			}
			SwitchChannel(ResolveChannel());
			StartFallbackWatchdog();
		}

		private string ResolveChannel()
		{
			// 自动模式先走 COM；绑定不到由看门狗在宽限期后切 ROT。
			// 其余三个模式都是强制单一通道。
			switch (_mode)
			{
				case UserConfig.InvokeModeRot:
					return UserConfig.InvokeModeRot;
				case UserConfig.InvokeModeRotWindow:
					return UserConfig.InvokeModeRotWindow;
				case UserConfig.InvokeModeWinEvent:
					return UserConfig.InvokeModeWinEvent;
				default:
					return UserConfig.InvokeModeCom;
			}
		}

		private void SwitchChannel(string channel)
		{
			// 防止 Stop() 内部触发的 ShowEnd 回调再次进入切换造成递归。
			if (_switching)
			{
				return;
			}
			_switching = true;
			try
			{
				SwitchChannelCore(channel);
			}
			finally
			{
				_switching = false;
			}
		}

		private void SwitchChannelCore(string channel)
		{
			if (_active != null)
			{
				IPptDriver old = _active;
				Unhook(old);
				old.Stop();
				_active = null;
			}
			if (channel == UserConfig.InvokeModeRot)
			{
				if (_rot == null)
				{
					_rot = new RotPptDriver();
				}
				Hook(_rot);
				_active = _rot;
			}
			else if (channel == UserConfig.InvokeModeRotWindow)
			{
				if (_rotWindow == null)
				{
					_rotWindow = new RotWindowPptDriver();
				}
				Hook(_rotWindow);
				_active = _rotWindow;
			}
			else if (channel == UserConfig.InvokeModeWinEvent)
			{
				if (_winEvent == null)
				{
					_winEvent = new WinEventPptDriver();
				}
				Hook(_winEvent);
				_active = _winEvent;
			}
			else
			{
				Hook(_com);
				_active = _com;
				_comBindDeadline = DateTime.Now.AddSeconds(8.0);
			}
			if (_mode == UserConfig.InvokeModeAuto)
			{
				_autoStageDeadline = DateTime.Now.AddSeconds(5.0);
			}
			_active.Initialize();
		}

		/// <summary>
		/// 自动模式看门狗：给 COM 一段绑定宽限期，超时仍拿不到 Application 就切 ROT；
		/// 已经切过去后不再来回抖。只在没有放映时切换。
		/// </summary>
		private void StartFallbackWatchdog()
		{
			StopFallbackWatchdog();
			if (_mode != UserConfig.InvokeModeAuto || DebugMode.IsEnabled)
			{
				return;
			}
			_fallbackTimer = new DispatcherTimer();
			_fallbackTimer.Interval = TimeSpan.FromMilliseconds(1000.0);
			_fallbackTimer.Tick += (object sender, EventArgs e) => FallbackToRotIfNeeded();
			_fallbackTimer.Start();
		}

		private void StopFallbackWatchdog()
		{
			if (_fallbackTimer != null)
			{
				_fallbackTimer.Stop();
				_fallbackTimer = null;
			}
		}

		public void Initialize()
		{
			_initialized = true;
			if (DebugMode.IsEnabled)
			{
				// 调试模式不接触 COM / ROT，直接置为放映中，延后触发让 ViewHelper 完成订阅。
				_debugShowing = true;
				ConfigHelper.Instance.IsShowing = true;
				ConfigHelper.Instance.IsPptShowTypeSpeaker = true;
				ConfigHelper.Instance.IsInitApplicationSuccessful = true;
				ConfigHelper.Instance.IsComOk = false;
				System.Windows.Application.Current.Dispatcher.BeginInvoke(
					new Action(() => OnShowBegin(this, EventArgs.Empty)), DispatcherPriority.Background);
				return;
			}
			SwitchChannel(ResolveChannel());
			StartFallbackWatchdog();
		}

		/// <summary>停止当前通道；同时在自动模式下，COM 绑定失败时切到 ROT 再试一次。</summary>
		public void Stop()
		{
			StopFallbackWatchdog();
			if (_active != null)
			{
				Unhook(_active);
				_active.Stop();
				_active = null;
			}
			_com.Stop();
			if (_rot != null)
			{
				_rot.Stop();
			}
			_initialized = false;
			_debugShowing = false;
		}

		/// <summary>
		/// COM 通道在自动模式下绑定失败时由调度层调用：切到 ROT 通道重试。
		/// 只在尚未进入放映时切换，避免放映中途更换驱动导致工具栏状态错乱。
		/// </summary>
		private void FallbackToRotIfNeeded()
		{
			if (_mode != UserConfig.InvokeModeAuto || DebugMode.IsEnabled)
			{
				return;
			}
			bool pptRunning = ProcessHelper.HasPowerPointProcess();
			bool wpsProcess = ProcessHelper.HasWppProcess();
			bool wpsForeground = ProcessHelper.IsWppForeground();
			bool wpsShowWindow = wpsProcess && ProcessHelper.HasWpsSlideShowWindow();
			DateTime now = DateTime.Now;
			if (wpsShowWindow)
			{
				if (_wpsShowWindowSince == DateTime.MinValue)
				{
					_wpsShowWindowSince = now;
				}
			}
			else
			{
				_wpsShowWindowSince = DateTime.MinValue;
			}
			if (pptRunning && !_lastPptRunning)
			{
				// 放映进程刚出现：给 COM 一段新的绑定宽限期，也给当前自动通道重置观察期。
				_comBindDeadline = DateTime.Now.AddSeconds(8.0);
				_autoStageDeadline = DateTime.Now.AddSeconds(5.0);
			}
			_lastPptRunning = pptRunning;

			// 放映窗口消失边沿：任何自动通道观测到都回 COM，让下一场从优先级头部重试。
			if (ConsumeAutoShowWindowGone())
			{
				Log.WriteDebug("Auto mode: show window ended, retry COM for next show.");
				SwitchChannel(UserConfig.InvokeModeCom);
				return;
			}

			// ① COM 失败：按新优先级先切窗口事件检测。
			if (_active == _com)
			{
				bool bindFailed = pptRunning && !_com.IsApplicationBound && DateTime.Now >= _comBindDeadline;
				bool hwndMissing = _com.IsShowingWithoutWindow;
				string boundPath = _com.BoundAppPath;
				bool boundOffice = boundPath.Length > 0 &&
					boundPath.IndexOf("wps", StringComparison.OrdinalIgnoreCase) < 0 &&
					boundPath.IndexOf("wpp", StringComparison.OrdinalIgnoreCase) < 0;
				bool wpsShowButComIdle = !_com.IsShowing && wpsShowWindow &&
					_wpsShowWindowSince != DateTime.MinValue &&
					(now - _wpsShowWindowSince).TotalSeconds >= 3.0;
				bool wpsShowing = boundOffice && !_com.IsShowing && wpsProcess && wpsForeground;
				if (!bindFailed && !hwndMissing && !wpsShowing && !wpsShowButComIdle)
				{
					return;
				}
				string reason = wpsShowButComIdle ? "WPS slide show window detected but COM not showing" :
					(wpsShowing ? "WPS running but COM bound to Office" :
					(hwndMissing ? "show HWND is zero" : "bind timeout"));
				Log.WriteDebug("PPT COM unavailable (" + reason + "), switching to WinEvent channel.");
				SwitchChannel(UserConfig.InvokeModeWinEvent);
				return;
			}

			if (IsShowing)
			{
				return;
			}

			// ② 窗口事件检测没有找到放映窗口：继续降级到 ROT。
			if (_active == _winEvent)
			{
				if (pptRunning && ProcessHelper.FindSlideShowWindow() == IntPtr.Zero &&
					now >= _autoStageDeadline)
				{
					Log.WriteDebug("Auto mode: WinEvent saw no slide show window, switching to ROT channel.");
					SwitchChannel(UserConfig.InvokeModeRot);
				}
				return;
			}

			// ③ 正常 ROT 流程拿不到放映信息：最后降级到 ROT窗口检测。
			// 强制 ROT 模式不进入本看门狗，所以不会被降级。
			if (_active == _rot)
			{
				bool rotFailed = _rot != null && _rot.ConsumeAutoFallbackNeeded() &&
					pptRunning && now >= _autoStageDeadline;
				if (rotFailed)
				{
					Log.WriteDebug("Auto mode: ROT normal flow unavailable, switching to ROT window detection.");
					SwitchChannel(UserConfig.InvokeModeRotWindow);
				}
			}
		}

		private bool ConsumeAutoShowWindowGone()
		{
			IPptDriver active = _active;
			RotPptDriver rot = active as RotPptDriver;
			if (rot != null && rot.ConsumeShowWindowGone())
			{
				return true;
			}
			WindowPptDriverBase windowDriver = active as WindowPptDriverBase;
			return windowDriver != null && windowDriver.ConsumeShowWindowGone();
		}

		public void NextPage()
		{
			if (DebugMode.IsEnabled)
			{
				_debugPage = Math.Min(DebugMode.SlidesCount, _debugPage + 1);
				OnNextSlide(this, EventArgs.Empty);
				return;
			}
			Active.NextPage();
		}

		public void PreviousPage()
		{
			if (DebugMode.IsEnabled)
			{
				_debugPage = Math.Max(1, _debugPage - 1);
				OnNextSlide(this, EventArgs.Empty);
				return;
			}
			Active.PreviousPage();
		}

		public void Exit()
		{
			if (DebugMode.IsEnabled)
			{
				_debugShowing = false;
				IsShowing = false;
				Environment.Exit(0);
				return;
			}
			Active.Exit();
		}

		public void GotoSlide(int index)
		{
			if (DebugMode.IsEnabled)
			{
				_debugPage = Math.Max(1, Math.Min(DebugMode.SlidesCount, index));
				OnNextSlide(this, EventArgs.Empty);
				return;
			}
			Active.GotoSlide(index);
		}

		public void SetPointerColor(int color)
		{
			Active.SetPointerColor(color);
		}

		public void UpdatePointerColor()
		{
			Active.UpdatePointerColor();
		}

		public void ResetPointerColor()
		{
			Active.ResetPointerColor();
		}

		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			_com.SetDebugSlideWindowHandle(hwnd);
		}

		/// <summary>缩略图导出交给当前通道；返回 false 时调用方回退到原 Slide 列表路径。</summary>
		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			if (DebugMode.IsEnabled)
			{
				return false;
			}
			return Active.ExportThumbnail(slideIndex, filePath, width, height);
		}
	}
}
