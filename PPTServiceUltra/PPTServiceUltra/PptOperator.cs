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
	/// 属性 / 方法 / 事件转发给当前通道。四套通道彼此独立：
	/// - ComPptDriver：注册表 COM（GetActiveObject + 事件）。
	/// - ComPlusPptDriver：Office/WPS 自动化对象 + CLSID 兜底（独立可选）。
	/// - RotPptDriver：ROT 枚举 + 后期绑定（含原窗口态兜底）。
	/// - WinEventPptDriver：窗口事件 + 键盘钩子（独立可选）。
	/// "自动"模式降级链：COM → COM增强 → WinEvent → ROT。
	/// </summary>
	public class PptOperator : IPptDriver
	{
		private readonly ComPptDriver _com = new ComPptDriver();
		private ComPlusPptDriver _comPlus;
		private RotPptDriver _rot;
		private WinEventPptDriver _winEvent;
		private IPptDriver _active;
		private string _mode = UserConfig.InvokeModeAuto;

		// ===== 诊断探针：当前实际生效的通道（测完删除）=====
		public string DiagnosticActiveChannel
		{
			get
			{
				IPptDriver a = Active;
				if (a == _com) return "COM";
				if (a == _comPlus) return "ComPlus";
				if (a == _winEvent) return "WinEvent";
				if (a == _rot) return "ROT";
				return a == null ? "null" : a.GetType().Name;
			}
		}

		// 放映中改调用方式时暂存，放映结束再真正切换；避免"配置已保存但通道没换"。
		private string _pendingMode;
		// 当前实际生效的通道名：用于判断是否真的需要重启驱动。
		private string _currentChannel = string.Empty;
		private bool _initialized;
		private bool _switching;
		private DispatcherTimer _fallbackTimer;
		private DateTime _comBindDeadline;
		// 自动降级链中当前通道的观察截止时间；WinEvent 到点仍无放映窗口才降级 ROT。
		private DateTime _autoStageDeadline = DateTime.MinValue;
		// 上次看门狗轮询时是否检测到放映进程：进程「从无到有」时给 COM 一段新的
		// 绑定宽限期，避免开机很久后才开 PPT 时，8 秒旧 deadline 已过、COM 还没
		// 来得及绑定就被立刻误判失败切到 ROT。
		private bool _lastPptRunning;

		// 上次看门狗轮询时是否检测到放映窗口：用于「放映窗口从无到有」边沿。
		// 编辑窗口与放映窗口是同一个 POWERPNT 进程，不能用进程出现做判据；
		// 只有放映窗口本身的出现才是「新一场开始」的可靠信号。
		private bool _lastShowWindowPresent;

		// 本场是否已经因「放映窗口出现」给过 COM 一次重试机会（避免每轮反复切通道抖动）。
		private bool _comRetriedThisShow;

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

			// 放映中切换的调用方式在放映结束后立即落地，不必重启程序。
			if (_pendingMode != null && !_switching && !DebugMode.IsEnabled &&
				_active != null && ReferenceEquals(sender, _active) && !IsShowing)
			{
				string pending = _pendingMode;
				_pendingMode = null;
				ApplyInvokeMode(pending);
				return;
			}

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
			if (!_initialized || DebugMode.IsEnabled)
			{
				_pendingMode = normalized;
				return;
			}
			// 放映中不打断当前通道，但必须暂存待应用模式；放映结束时兑现。
			if (IsShowing)
			{
				_pendingMode = normalized;
				_mode = normalized;
				StopFallbackWatchdog();
				return;
			}
			_pendingMode = null;
			_mode = normalized;
			// 目标通道与当前一致时不重启驱动：否则改主题等无关设置也会重置通道，
			// 抢走焦点并让下拉框难以操作。
			string target = ResolveChannel();
			if (target != _currentChannel)
			{
				SwitchChannel(target);
			}
			StartFallbackWatchdog();
		}

		private string ResolveChannel()
		{
			// 自动降级链：COM → COM增强 → WinEvent → ROT；强制模式按用户选择。
			if (_mode == UserConfig.InvokeModeComPlus)
			{
				return UserConfig.InvokeModeComPlus;
			}
			if (_mode == UserConfig.InvokeModeRot)
			{
				return UserConfig.InvokeModeRot;
			}
			if (_mode == UserConfig.InvokeModeWinEvent)
			{
				return UserConfig.InvokeModeWinEvent;
			}
			return UserConfig.InvokeModeCom;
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
			if (channel == UserConfig.InvokeModeComPlus)
			{
				if (_comPlus == null)
				{
					_comPlus = new ComPlusPptDriver();
				}
				Hook(_comPlus);
				_active = _comPlus;
			}
			else if (channel == UserConfig.InvokeModeRot)
			{
				if (_rot == null)
				{
					_rot = new RotPptDriver();
				}
				Hook(_rot);
				_active = _rot;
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
			_currentChannel = channel;
			_active.Initialize();
		}

		/// <summary>
		/// 自动模式看门狗：COM 失败先切 WinEvent，仍观测不到放映窗口再切 ROT；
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
			// 启动时就按用户配置选择通道，避免强制 WinEvent / ROT 时仍先启动 COM
			// 而产生无意义的 RPC_E_CALL_REJECTED 日志（MainWindow 随后 ApplyCurrent 幂等）。
			_mode = UserConfig.NormalizeInvokeMode(UserConfigManager.Load().PptInvokeMode);
			_pendingMode = null;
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
			if (_comPlus != null)
			{
				_comPlus.Stop();
			}
			if (_rot != null)
			{
				_rot.Stop();
			}
			if (_winEvent != null)
			{
				_winEvent.Stop();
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
				// 放映进程刚出现：给 COM 一段新的绑定宽限期，也重置自动通道观察期。
				_comBindDeadline = DateTime.Now.AddSeconds(8.0);
				_autoStageDeadline = DateTime.Now.AddSeconds(5.0);
			}
			_lastPptRunning = pptRunning;

			// ① 当前在 COM：绑定失败 / HWND 为 0 时切 ROT。
			// 必须同时满足「放映进程确实在运行」——否则开机后没有放映进程时，
			// 8 秒宽限期一到就会因"绑不到"误切 ROT 并永久锁死。
			if (_active == _com)
			{
				bool bindFailed = pptRunning && !_com.IsApplicationBound && DateTime.Now >= _comBindDeadline;
				bool hwndMissing = _com.IsShowingWithoutWindow;
				// WPS 与 Office 共存：GetActiveObject("PowerPoint.Application") 常绑到 Office，
				// 收不到 WPS 的放映事件 → WPS 放映无工具栏。若 WPS 进程在跑、而 COM 绑到的
				// 路径不是 WPS（且 COM 侧未放映），说明很可能绑错了应用，交给 ROT 通道识别。
				string boundPath = _com.BoundAppPath;
				bool boundOffice = boundPath.Length > 0 &&
					boundPath.IndexOf("wps", StringComparison.OrdinalIgnoreCase) < 0 &&
					boundPath.IndexOf("wpp", StringComparison.OrdinalIgnoreCase) < 0;
				// 检测到 WPS 放映窗口后先等 3 秒，让兼容 COM 模式有机会发出 ShowBegin；
				// 超时仍没进入放映态才交给 ROT 接管，避免误伤 WPS 兼容 COM 正常工作的情况。
				// 新版 WPS 可能自己注册 PowerPoint.Application，COM 看似绑定成功，
				// 却收不到 ShowBegin，旧判据（绑错 Office / 绑定超时）都不会触发。
				bool wpsShowButComIdle = !_com.IsShowing && wpsShowWindow &&
					_wpsShowWindowSince != DateTime.MinValue &&
					(now - _wpsShowWindowSince).TotalSeconds >= 3.0;
				bool wpsShowing = boundOffice && !_com.IsShowing && wpsProcess && wpsForeground;
				// 通用兜底：COM 绑上了（IsApplicationBound 为 true），但观察期内既没进入
				// 放映态、窗口检测却又确实看到了放映窗口——说明 COM 这条路收不到事件
				// （本机 COM 损坏的典型表现：能 GetActiveObject，但 SlideShowBegin 不来）。
				// 此时不能靠 bindFailed / hwndMissing 判据（前者要求未绑定、后者要求已进入放映），
				// 必须单独识别，否则自动模式会永远卡在 COM 通道、一点工具栏都不出。
				bool comIdleButShowWindow = _com.IsApplicationBound && !_com.IsShowing &&
					ProcessHelper.FindSlideShowWindow() != IntPtr.Zero &&
					now >= _comBindDeadline;
				if (!bindFailed && !hwndMissing && !wpsShowing && !wpsShowButComIdle && !comIdleButShowWindow)
				{
					return;
				}
				string reason = comIdleButShowWindow ? "COM bound but slide show window seen" :
					(wpsShowButComIdle ? "WPS slide show window detected but COM not showing" :
					(wpsShowing ? "WPS running but COM bound to Office" :
					(hwndMissing ? "show HWND is zero" : "bind timeout")));
				// COM 失效时直接切 WinEvent（与引入 COM增强通道之前一致）。
				// 本机 COM 是"能绑定但收不到事件"，COM增强通道内部同样依赖 COM，
				// 切过去也只是再等一轮，反而延误降级。
				Log.WriteDebug("PPT COM unavailable (" + reason + "), switching to WinEvent channel.");
				SwitchChannel(UserConfig.InvokeModeWinEvent);
				return;
			}

			// ② 当前在 ROT：一场放映结束后回切 COM，让下一场先尝试 COM。
			// 触发 ROT 的原因只是"这一场 COM 出了异常"，不代表 COM 永久坏了——
			// 若因此锁死在 ROT，用户重启/换回 Office 后就再也走不到 COM。
			// 判据用 ROT 轮询观测到的"放映窗口从有到无"边沿：它不像进程退出那样
			// 被 Office 后台常驻的 POWERPNT 干扰，也不依赖 ShowBegin/ShowEnd 是否走全。
			// 先消费边沿标志：即使 IsShowing 因 ShowEnd 尚未走完还是 true，
			// 只要 ROT 观测到放映窗口消失，下一场就应该重新尝试 COM。
			bool showWindowGone = _active == _rot && _rot != null && _rot.ConsumeShowWindowGone();
			if (showWindowGone)
			{
				// 若 COM 依旧异常，看门狗会在宽限期后再次切回 ROT，不影响这一场的可用性。
				Log.WriteDebug("Auto mode: show window ended, retry COM for next show.");
				SwitchChannel(UserConfig.InvokeModeCom);
				// 新一场允许再给 COM 一次机会（重置「本场已重试」标记）。
				_comRetriedThisShow = false;
				return;
			}

			// ②-b 新一场开始时，给 COM 一次重试机会（不限当前通道）。
			// 背景：上一场结束放映时 COM 若持续忙 >3 秒（连续6次失败），绑定会被断开、
			// 看门狗切到 WinEvent/ROT。而「窗口消失回切 COM」只对 ROT 生效，
			// 卡在 WinEvent 时没有回切路径 → 下一场不用 COM（用户实测问题）。
			// 编辑窗口与放映窗口同属一个 POWERPNT 进程，不能用「进程出现」判新场，
			// 这里用「放映窗口从无到有」边沿作为「新一场开始」的可靠信号。
			// 每场只重试一次（_comRetriedThisShow），避免每轮切通道抖动。
			bool showWindowPresent = ProcessHelper.FindSlideShowWindow() != IntPtr.Zero;
			if (showWindowPresent && !_lastShowWindowPresent)
			{
				// 放映窗口刚出现 = 新一场开始。
				_comRetriedThisShow = false;
			}
			if (!showWindowPresent)
			{
				// 放映窗口消失：本场结束，下一场重新允许重试。
				_comRetriedThisShow = false;
			}
			_lastShowWindowPresent = showWindowPresent;

			if (showWindowPresent && _active != _com && !_comRetriedThisShow &&
				!_switching)
			{
				_comRetriedThisShow = true;
				// 给 COM 一段新的绑定宽限期，避免刚切过去就因旧 deadline 过期被误判失败。
				_comBindDeadline = DateTime.Now.AddSeconds(8.0);
				Log.WriteDebug("Auto mode: new show window detected, retry COM channel once.");
				SwitchChannel(UserConfig.InvokeModeCom);
				return;
			}

			if (IsShowing)
			{
				return;
			}

			// ③ COM增强观察期后仍未进入放映：降级到 WinEvent。
			// 判据用「是否进入放映态」而不是「进程在不在跑」：
			// 进程在跑但通道没反应才是真正需要降级的情况。
			if (_active == _comPlus && now >= _autoStageDeadline && !_comPlus.IsShowing)
			{
				Log.WriteDebug("Auto mode: COM+ saw no slide show, switching to WinEvent channel.");
				SwitchChannel(UserConfig.InvokeModeWinEvent);
				return;
			}

			// ④ WinEvent 观察期后仍找不到放映窗口：降级到原 ROT 通道（含窗口态兜底）。
			if (_active == _winEvent && pptRunning &&
				ProcessHelper.FindSlideShowWindow() == IntPtr.Zero && now >= _autoStageDeadline)
			{
				Log.WriteDebug("Auto mode: WinEvent saw no slide show window, switching to ROT channel.");
				SwitchChannel(UserConfig.InvokeModeRot);
				return;
			}

			// ⑤ 最终兜底：任何非 COM 通道在观察期内都没进入放映态，
			// 但窗口检测确实看到了放映窗口——说明这条通道没反应，
			// 继续降级到 ROT，避免卡死在某个失效通道上。
			if (_active != null && _active != _com && !_active.IsShowing &&
				pptRunning && ProcessHelper.FindSlideShowWindow() != IntPtr.Zero &&
				now >= _autoStageDeadline)
			{
				Log.WriteDebug("Auto mode: slide show window seen but channel inactive, switching to ROT channel.");
				SwitchChannel(UserConfig.InvokeModeRot);
			}
		}

		public void NextPage()
		{
			// 工具主动翻页前先摆稳层级（放映 ← 批注 ← 工具栏）。用轻量模式：
			// 只补 z 序、不切 Topmost、不跟尺寸——Topmost 翻转会让批注层闪一下，
			// 翻页笔每次翻页都走这里，必须用轻量版。
			AnnotationController.ApplyForegroundChain(lightweight: true);
			if (DebugMode.IsEnabled)
			{
				_debugPage = Math.Min(DebugMode.SlidesCount, _debugPage + 1);
				OnNextSlide(this, EventArgs.Empty);
				return;
			}
			Active.NextPage();
			// 缩略图导出期间周期页码同步被暂停；翻页命令完成后补一次同步。
			// 放在 Active.NextPage() 之后，避免 300ms tick 抢在 PPT 真正切页前消费请求。
			PptAnalyzer.RequestManualPageSync();
		}

		public void PreviousPage()
		{
			AnnotationController.ApplyForegroundChain(lightweight: true);
			if (DebugMode.IsEnabled)
			{
				_debugPage = Math.Max(1, _debugPage - 1);
				OnNextSlide(this, EventArgs.Empty);
				return;
			}
			Active.PreviousPage();
			PptAnalyzer.RequestManualPageSync();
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
			// 跳转页是权威页码：导出期间直接用它刷新，避免再读滞后的 COM。
			PptAnalyzer.RequestManualPageSync(index);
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
