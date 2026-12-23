using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Office.Core;
using Microsoft.Office.Interop.PowerPoint;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
	/// <summary>
	/// COM 调用通道：原 PptOperator 的注册表 COM 实现，逻辑保持不动，
	/// 仅实现 IPptDriver 供 PptOperator 调度。
	/// </summary>
	public sealed class ComPptDriver : IPptDriver
	{
		private int _times;

		// 放映中 COM 探测持续失败时，累计到阈值断开绑定，让调度层的自动回退有机会
		// 切到其它通道；任一次探测成功即清零。
		private const int MaxConsecutiveComFailures = 6;
		private int _consecutiveComFailures;

		// 放映前的 COM 异常会直接影响放映识别和工具栏显示：这类异常必须立即清掉
		// 旧绑定，下一轮重新获取活动对象并重挂事件。重绑本身也设上限，避免异常
		// 持续时无限重绑、反复刷同一条日志；到上限后保持未绑定，交给调度层降级。
		private const int MaxPreShowComRebinds = 6;
		private int _preShowComRebindCount;
		private bool _preShowRebindLimitReached;

		private Microsoft.Office.Interop.PowerPoint.Application _app;

		// COM 绑到的应用标识（取自 app.Path/Name）。Office 与 WPS 同时打开时，
		// GetActiveObject("PowerPoint.Application") 可能绑到 Office 而非正在放映的 WPS，
		// 调度层据此判断是否需要切 ROT 通道。
		private string _boundAppPath;

		private Stopwatch _stopwatch;

		private bool _isShowTypeSpeaker;

		// COM 事件与启动轮询可能在极短时间内同时命中同一场放映。IsShowing 要到
		// 一堆 COM 准备工作之后才置位，这段窗口期用进入标志挡住重复进入，
		// 否则会重复触发 ShowBegin，进而建出两个工具栏。
		private bool _isHandlingShowBegin;

		// 放映开始时 PPT COM 可能瞬时拒绝（RPC_E_CALL_REJECTED 0x80010001），典型场景是
		// CheckMainObject() 里读 SlideShowWindow.HWND。此时隔 ShowBeginRetryInterval 秒重试，
		// 累计 ShowBeginMaxRetryCount 次仍失败则放弃，避免无限重试；任一成功即清零计数。
		private const int ShowBeginRetryIntervalSeconds = 10;
		private const int ShowBeginMaxRetryCount = 6;
		private int _showBeginRetryCount;
		private DispatcherTimer _showBeginRetryTimer;

		private SlideShowWindow _slideShowWindow;

		private const int PptProcessCheckInterval = 2500;

		private static readonly int MinPageTurningTimerSpan = 30;

		// PPT 进程刚启动 / COM 忙时快速重试；进入放映后由 COM 事件接管。
		private static readonly int CheckPptRetryInterval = 500;

		// 放映中的兜底探测间隔：事件接管后仍保持低频轮询，
		// 用于在 ShowEnd 事件丢失时把「IsShowing 卡在 true」的残留状态纠正回来。
		private static readonly int ClearEmptyCheckInterval = 2500;

		// 「IsShowing 卡在 true」的自愈宽限期（秒）：
		// 进入放映后的这段时间内不判定为卡死，避免 COM 尚未建立放映窗口时误复位。
		private const double StuckShowingGraceSeconds = 6.0;

		// 最近一次进入放映的时刻（用于自愈宽限期判定）。
		private DateTime _showingSince = DateTime.MinValue;

		private readonly DispatcherTimer _checkPowerPointTimer = new DispatcherTimer();

		private readonly DispatcherTimer _clearEmptyPowerPointTimer = new DispatcherTimer();

		// /debug 模拟放映状态（不接触任何 Office COM 对象）
		private int _debugPage = 1;
		private int _slidesCount;
		private string _pptFilePath;
		private List<Slide> _slides = new List<Slide>();
		private PpSlideShowRangeType _showRangeType;

		public bool IsShowing { get; set; }

		public Color PointerColor { get; set; }

		public int SlidesCount
		{
			get { return DebugMode.IsEnabled ? DebugMode.SlidesCount : _slidesCount; }
			private set { _slidesCount = value; }
		}

		public string PptFilePath
		{
			get { return DebugMode.IsEnabled ? "debug://simulated-slideshow" : _pptFilePath; }
			private set { _pptFilePath = value; }
		}

		public List<Slide> Slides
		{
			get { return _slides; }
			private set { _slides = value ?? new List<Slide>(); }
		}

		public Presentation Presentation { get; private set; }

		public IntPtr SlideShowWindowIntPtr { get; private set; }

		public PpSlideShowRangeType ShowRangeType
		{
			get { return DebugMode.IsEnabled ? PpSlideShowRangeType.ppShowAll : _showRangeType; }
			private set { _showRangeType = value; }
		}

		public PpSlideShowPointerType PointerType
		{
			get
			{
				PpSlideShowPointerType type = PpSlideShowPointerType.ppSlideShowPointerNone;
				SyntacticSugar.TryComAction(() =>
				{
					type = _slideShowWindow?.View.PointerType ?? PpSlideShowPointerType.ppSlideShowPointerNone;
				});
				return type;
			}
			set
			{
				SyntacticSugar.TryComAction(() =>
				{
					if (_slideShowWindow != null)
					{
						_slideShowWindow.View.PointerType = value;
					}
				});
			}
		}

		public int CurrentShowPosition
		{
			get
			{
				if (DebugMode.IsEnabled)
				{
					return _debugPage;
				}
				try
				{
					return _slideShowWindow.View.CurrentShowPosition;
				}
				catch
				{
					return 1;
				}
			}
		}

		public int EndingSlide => DebugMode.IsEnabled ? DebugMode.SlidesCount : Presentation.SlideShowSettings.EndingSlide;

		public int StartingSlide => DebugMode.IsEnabled ? 1 : Presentation.SlideShowSettings.StartingSlide;

		public PpSlideShowType? PptShowType => DebugMode.IsEnabled
			? (PpSlideShowType?)PpSlideShowType.ppShowTypeSpeaker
			: Presentation.SlideShowSettings.ShowType;

		public event EventHandler ShowBegin;

		public event EventHandler ShowEnd;

		public event EventHandler NextSlide;

		private void SetSlideAdvanceOnClickProperty(MsoTriState value)
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				if (Slides == null || !Slides.Any())
				{
					return;
				}
				foreach (Slide slide in Slides)
				{
					slide.SlideShowTransition.AdvanceOnClick = value;
				}
			});
		}

		public void PreviousPage()
		{
			if (DebugMode.IsEnabled)
			{
				DebugSetPage(_debugPage - 1);
				return;
			}
			if (_stopwatch.ElapsedMilliseconds < MinPageTurningTimerSpan)
			{
				return;
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				Task.Run(() =>
				{
					_slideShowWindow.View.Previous();
				});
			});
		}

		public void NextPage()
		{
			if (DebugMode.IsEnabled)
			{
				DebugSetPage(_debugPage + 1);
				return;
			}
			if (_stopwatch.ElapsedMilliseconds < MinPageTurningTimerSpan)
			{
				return;
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				Task.Run(() =>
				{
					_slideShowWindow.View.Next();
				});
			});
		}

		public void Exit()
		{
			if (DebugMode.IsEnabled)
			{
				IsShowing = false;
				// 调试模式直接终止进程，绕过主窗口关闭保护 / 模拟放映窗口等所有 Closing 拦截，
				// 保证「结束放映」和 ESC 都能立即干净退出，不留后台进程。
				// 调试模式不启动 DefenderGuardian，无需 OnExit 里的收尾。
				System.Environment.Exit(0);
				return;
			}
			// 结束放映时把焦点交还放映窗口，让 ESC / 退出由演示程序处理。
			// 不能裸读 _app.HWND：运行期 COM 自愈（连续失败断开、TryCleanComObject）
			// 会把 _app 置空，此时点「结束放映」就抛空引用，且异常发生在
			// TryCatchAction 之外，会中断整个退出流程（放映结束不了）。
			// 放映窗口句柄另存于 SlideShowWindowIntPtr，用它兜底并整体保护。
			try
			{
				IntPtr hwnd = _app != null ? (IntPtr)_app.HWND : SlideShowWindowIntPtr;
				if (hwnd != IntPtr.Zero)
				{
					SetActive(hwnd);
				}
			}
			catch (Exception ex)
			{
				Log.WriteError("ComPptDriver.Exit SetActive: " + ex.Message);
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				Task.Run(() =>
				{
					PptAnalyzer.StopAnalyzeAllAsyn();
					// 同样保护：_slideShowWindow 也可能已被自愈逻辑置空，
					// 后台线程上的空引用无人捕获，会静默吞掉「结束放映」。
					if (_slideShowWindow == null)
					{
						return;
					}
					_slideShowWindow.View.Exit();
				});
			});
		}

		public void GotoSlide(int index)
		{
			if (DebugMode.IsEnabled)
			{
				DebugSetPage(index);
				return;
			}
			// 跳页时临时摘掉 NextSlide 事件，避免 COM 回调与跳页并发。
			//
			// 关键：AddEventHandler 必须放在 finally 里。旧写法是
			// 「Remove → GotoSlide → Add」，一旦 GotoSlide 抛异常（PPT 忙、
			// 放映窗口已销毁等），Add 永远不执行 → SlideShowNextSlide 订阅
			// 永久丢失；更严重的是同时丢掉的还有 SlideShowEnd 的订阅，
			// 于是下一场放映的 ShowEnd 不来 → IsShowing 卡在 true →
			// 之后每一场放映的 ShowBegin 都被「if (IsShowing) return;」
			// 静默挡掉，工具栏永久消失且 log 里没有任何 COM 异常，
			// 只能重启进程才恢复。
			bool removed = false;
			try
			{
				new ComAwareEventInfo(typeof(EApplication_Event), "SlideShowNextSlide").RemoveEventHandler(_app, new EApplication_SlideShowNextSlideEventHandler(OnSlideShowNextSlide));
				removed = true;
			}
			catch (Exception ex)
			{
				// 摘不掉就照常跳页，不能因为退订失败而放弃跳页。
				Log.WriteDebug("GotoSlide remove event failed: " + ex.Message);
			}
			try
			{
				_slideShowWindow.View.GotoSlide(index, MsoTriState.msoFalse);
			}
			finally
			{
				if (removed)
				{
					try
					{
						new ComAwareEventInfo(typeof(EApplication_Event), "SlideShowNextSlide").AddEventHandler(_app, new EApplication_SlideShowNextSlideEventHandler(OnSlideShowNextSlide));
					}
					catch (Exception ex)
					{
						Log.WriteError("GotoSlide re-add SlideShowNextSlide event failed: " + ex.Message);
					}
				}
			}
			_slideShowWindow.Activate();
		}

		/// <summary>把模拟放映窗口的 HWND 交给本类，供窗口定位 / 置顶 / 批注层对齐使用。</summary>
		public void SetDebugSlideWindowHandle(IntPtr hwnd)
		{
			SlideShowWindowIntPtr = hwnd;
		}

		public void ResetPageState()
		{
			_slidesCount = 1;
			_debugPage = 1;
		}

		/// <summary>COM 通道缩略图导出：返回 false，沿用 PptAnalyzer 原有的强类型 Slide 路径。</summary>
		public bool ExportThumbnail(int slideIndex, string filePath, int width, int height)
		{
			return false;
		}

		private void DebugSetPage(int index)
		{
			if (index < 1)
			{
				index = 1;
			}
			if (index > DebugMode.SlidesCount)
			{
				index = DebugMode.SlidesCount;
			}
			if (index == _debugPage)
			{
				return;
			}
			_debugPage = index;
			OnNextSlide();
		}

		public void UpdatePointerColor()
		{
			// 放映未开始 / 已结束时不碰 COM：放映窗口的 View 此时常处于销毁中，
			// 读 PointerColor 会得到 0x80048010 / RPC_E_CALL_REJECTED。
			if (!IsShowing || _slideShowWindow == null)
			{
				return;
			}
			SyntacticSugar.TryComAction(() =>
			{
				Color red = Colors.Red;
				string text = (_slideShowWindow?.View.PointerColor.RGB ?? 0).ToString("X2").PadLeft(6, '0');
				red.R = Convert.ToByte(text.Substring(4, 2), 16);
				red.G = Convert.ToByte(text.Substring(2, 2), 16);
				red.B = Convert.ToByte(text.Substring(0, 2), 16);
				PointerColor = red;
			});
		}

		public void SetPointerColor(int color)
		{
			SyntacticSugar.TryComAction(() =>
			{
				PointerType = PpSlideShowPointerType.ppSlideShowPointerPen;
				_slideShowWindow.View.PointerColor.RGB = color;
			});
		}

		/// <summary>
		/// 放映结束：只把 Office 原生画笔颜色复位为默认色，不改指针类型
		/// （SetPointerColor 会强制切到画笔，放映结束时调用会把鼠标态弄乱）。
		/// 注意：本方法由 ShowEnd 调用，此时放映已经结束，_slideShowWindow 指向的
		/// COM 对象正在/已被 PowerPoint 释放。继续往它的 View.PointerColor 写值必然
		/// 抛 0x80048010（对象不存在）/ 0x80010001（拒绝），旧实现靠 TryComAction
		/// 吞掉异常，但每场放映结束都会产生一轮 COM 异常，且污染 RCW 引用计数。
		/// 因此放映已结束时只复位内部缓存值——下次放映 UpdatePointerColor 会重新
		/// 从COM读取，颜色不会错；只有放映仍在进行时才真正写 COM。
		/// </summary>
		public void ResetPointerColor()
		{
			PointerColor = PenSettings.DefaultColor;
			if (!IsShowing || _slideShowWindow == null)
			{
				return;
			}
			SyntacticSugar.TryComAction(() =>
			{
				Color c = PenSettings.DefaultColor;
				_slideShowWindow.View.PointerColor.RGB = (c.B << 16) | (c.G << 8) | c.R;
			});
		}

		private bool CheckMainObject()
		{
			if (_slideShowWindow == null)
			{
				Log.WriteError("SlideShowWindowIsNull");
				return false;
			}
			SlideShowWindowIntPtr = (IntPtr)(_slideShowWindow?.HWND).Value;
			Presentation = _slideShowWindow?.Presentation;
			if (Presentation == null)
			{
				Log.WriteError("PresentationIsNull");
				return false;
			}
			return true;
		}

		private void OnShowBegin()
		{
			ShowBegin?.Invoke(null, EventArgs.Empty);
		}

		private void OnShowEnd()
		{
			ShowEnd?.Invoke(null, EventArgs.Empty);
		}

		private void OnNextSlide()
		{
			NextSlide?.Invoke(this, EventArgs.Empty);
		}

		[DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
		private static extern bool SetActive(IntPtr hWnd);

		/// <summary>COM 通道是否已绑定可用的 Application；"自动"模式据此决定是否回退到 ROT 通道。</summary>
		public bool IsApplicationBound
		{
			get { return _app != null; }
		}

		/// <summary>COM 当前绑定到的应用路径；未绑定返回空字符串。供调度层判断绑的是 Office 还是 WPS。</summary>
		public string BoundAppPath
		{
			get { return _boundAppPath ?? string.Empty; }
		}

		/// <summary>
		/// 已经进入放映却拿不到放映窗口句柄——这正是本机 COM 损坏时的表现。
		/// 调度层据此在"自动"模式下切到 ROT 通道。
		/// </summary>
		public bool IsShowingWithoutWindow
		{
			get { return IsShowing && SlideShowWindowIntPtr == IntPtr.Zero; }
		}

		/// <summary>关闭本通道的定时器并释放 COM 引用，由调度层在切换通道/退出时调用。</summary>
		public void Stop()
		{
			bool wasShowing = IsShowing;
			_consecutiveComFailures = 0;
			ResetPreShowRebindState();
			_checkPowerPointTimer.Stop();
			_clearEmptyPowerPointTimer.Stop();
			if (_showBeginRetryTimer != null)
			{
				_showBeginRetryTimer.Stop();
			}
			TryCleanComObject();
			IsShowing = false;
			ConfigHelper.Instance.IsShowing = false;
			if (wasShowing)
			{
				OnShowEnd();
			}
		}

		public void Initialize()
		{
			_stopwatch = new Stopwatch();
			_consecutiveComFailures = 0;
			ResetPreShowRebindState();
			if (DebugMode.IsEnabled)
			{
				// 不启动任何 PowerPoint 进程轮询 / COM 调用，直接置为「正在放映」。
				_stopwatch.Start();
				IsShowing = true;
				ConfigHelper.Instance.IsShowing = true;
				_showingSince = DateTime.Now;
				ConfigHelper.Instance.IsPptShowTypeSpeaker = true;
				ConfigHelper.Instance.IsInitApplicationSuccessful = true;
				// 关闭上报，避免无网络环境下尝试联网。
				ConfigHelper.Instance.IsComOk = false;
				// 延后到 OnStartup 返回之后再触发，确保 ViewHelper 已订阅 ShowBegin。
				System.Windows.Application.Current.Dispatcher.BeginInvoke(
					new Action(OnShowBegin), DispatcherPriority.Background);
				return;
			}
			// 自动模式下每次放映结束会切回 COM 重新 Initialize；Tick 必须先退再挂，
			// 否则处理器被重复订阅，每轮探测执行多次、日志刷屏且状态机错乱。
			_checkPowerPointTimer.Tick -= CheckPowerPointProcess;
			_checkPowerPointTimer.Tick += CheckPowerPointProcess;
			_checkPowerPointTimer.Interval = TimeSpan.FromMilliseconds(CheckPptRetryInterval);
			_checkPowerPointTimer.Start();
			_clearEmptyPowerPointTimer.Tick -= ClearEmptyPowerPointProcess;
			_clearEmptyPowerPointTimer.Tick += ClearEmptyPowerPointProcess;
			_clearEmptyPowerPointTimer.Interval = TimeSpan.FromMilliseconds(2500.0);
			CheckPowerPointProcess();
		}

		private void CheckPowerPointProcess(object sender, EventArgs e)
		{
			CheckPowerPointProcess();
			if (_times++ > 10)
			{
				_times = 0;
				GC.Collect();
				GC.WaitForPendingFinalizers();
			}
		}

		private void ClearEmptyPowerPointProcess(object sender, EventArgs e)
		{
			ClearEmptyPowerPointProcess();
		}

		private void CheckPowerPointProcess()
		{
			// 放映前重绑次数已用尽：保持未绑定状态，等待调度层降级；不再每轮
			// 用同一个失效绑定刷日志。放映中不受此限制，自愈探测仍照常执行。
			if (!IsShowing && _preShowRebindLimitReached)
			{
				return;
			}
			// 全量导出期间 Slide.Export 正占演示程序主线程，跳过本轮 COM 探测
			// （InitializeControl / SelfHealStuckShowingState 等），避免和导出抢主线程。
			// 本通道的放映开始/结束靠 COM 事件（SlideShowBegin/End），导出期间照常到达；
			// 导出结束后探测立即恢复，几秒的兜底延迟可接受。
			if (PptAnalyzer.IsExportingAll)
			{
				return;
			}
			if (!ProcessHelper.HasPowerPointProcess())
			{
				return;
			}
			try
			{
				// 已挂上 COM 就不要每轮都反注册/重注册事件（GetActiveObject 在 PPT 忙时会
				// 抛 RPC_E_CALL_REJECTED，旧逻辑此时把 _app 置空，下一次探测要再等 2.5s，
				// 累积起来就是「启动后 6~14s 才看到工具栏」）。
				if (_app == null)
				{
					CreatePowerPointApplication();
				}
				// 连续失败计数不在开头清零：InitializeControl() / SelfHealStuckShowingState()
				// 等后续 COM 调用仍可能失败（如 RPC 服务器不可用 0x800706BA）。
				// 若在这里就清零，下一轮 catch 又从 0 累加到 1，永远到不了
				// MaxConsecutiveComFailures，断开绑定降级永不触发、看门狗也不切通道，
				// 卡死在 COM → 此后放映都不出工具栏。清零只在整轮探测成功后进行（见 try 末尾）。
				InitializeControl();
				if (IsShowing)
				{
					// 放映中：事件已接管，但**不能**把检测定时器彻底停掉。
					//
					// 旧逻辑在这里 Stop()，此后唯一的探测来源就是 COM 事件。
					// 一旦某场放映的 ShowEnd 没送达（编辑窗口改页码、放映窗口被
					// 异常销毁、事件订阅在中途异常时丢失），IsShowing 就永久卡在
					// true：下一场放映的 ShowBegin 会被「if (IsShowing) return;」
					// 静默挡掉，看门狗也因为 IsShowing 为 true 而从不降级 ——
					// 表现为「此后所有放映都不出工具栏，只能重启进程」。
					//
					// 这里改成低频（2.5s）继续探测：放映中本来就是低频场景，
					// COM 开销可忽略，但保住了唯一的自救入口。
					_checkPowerPointTimer.Interval = TimeSpan.FromMilliseconds(ClearEmptyCheckInterval);
					if (!_checkPowerPointTimer.IsEnabled)
					{
						_checkPowerPointTimer.Start();
					}
					_clearEmptyPowerPointTimer.Start();
					// 兜底自愈：放映中也要检查「IsShowing 是否卡住」。
					// 这一步是「此后所有放映都不出工具栏、只能重启进程」的最后一道防线：
					// 用 COM 真实的放映窗口数量来判定，而不是相信本地的 IsShowing 标志。
					SelfHealStuckShowingState();
				}
				else
				{
					// 放映尚未开始（或启动时已经在放映、ShowBegin 事件被错过）：
					// 保持短间隔轮询，按当前 SlideShowWindows 补一次检测。
					_checkPowerPointTimer.Interval = TimeSpan.FromMilliseconds(CheckPptRetryInterval);
					if (!_checkPowerPointTimer.IsEnabled)
					{
						_checkPowerPointTimer.Start();
					}
					_clearEmptyPowerPointTimer.Stop();
				}
				// 整轮 COM 探测成功完成，才清零连续失败计数和放映前重绑计数。
				_consecutiveComFailures = 0;
				ResetPreShowRebindState();
			}
			catch (COMException ex) when (ex.HResult == unchecked((int)0x80048010))
			{
				if (HandlePreShowComFailure("object no longer exists", ex))
				{
					return;
				}
				// 0x80048010「对象不存在」是确定性通道失效（放映结束关闭文件后，
				// 原 Application RCW 变僵尸），不是"忙"，重试再多也不会恢复。
				// 立即断开绑定，让看门狗切 ROT 或下一轮重新 GetActiveObject。
				Log.WriteError("PPT COM object no longer exists, dropping binding: " + ex.Message);
				TryCleanComObject();
				_consecutiveComFailures = 0;
			}
			catch (COMException ex) when (SyntacticSugar.IsTransientComException(ex))
			{
				// 放映前的忙/失效会挡住放映识别和工具栏显示，直接清绑定重连。
				// 放映中的同类异常仍按原逻辑退避，避免误把放映中的局部读取失败
				// 当作整条通道失效。
				if (HandlePreShowComFailure("busy/transient", ex))
				{
					return;
				}
				_consecutiveComFailures++;
				Log.WriteError("PPT COM busy (transient), will retry: " + ex.Message);
				if (_consecutiveComFailures >= MaxConsecutiveComFailures)
				{
					Log.WriteError("PPT COM unavailable for " + _consecutiveComFailures +
						" consecutive checks, dropping binding for fallback.");
					_app = null;
					_consecutiveComFailures = 0;
					ConfigHelper.Instance.IsInitApplicationSuccessful = false;
				}
			}
			catch (Exception ex)
			{
				if (HandlePreShowComFailure("failure", ex))
				{
					return;
				}
				_app = null;
				_consecutiveComFailures = 0;
				ConfigHelper.Instance.IsInitApplicationSuccessful = false;
			}
		}

		/// <summary>
		/// 放映前的 COM 失败必须重绑：旧 Application 引用或事件订阅一旦失效，
		/// 再重试下去只会刷日志，放映识别和工具栏显示都不会恢复。
		/// 返回 true 表示本次失败已按放映前策略处理，调用方不再走放映中的计数逻辑。
		/// </summary>
		private bool HandlePreShowComFailure(string reason, Exception ex)
		{
			if (IsShowing || DebugMode.IsEnabled)
			{
				return false;
			}
			if (_preShowRebindLimitReached)
			{
				return true;
			}
			_preShowComRebindCount++;
			string detail = ex == null ? string.Empty : ex.Message;
			Log.WriteError("PPT COM pre-show " + reason + " (" + _preShowComRebindCount +
				"/" + MaxPreShowComRebinds + "), rebinding: " + detail);
			if (_preShowComRebindCount >= MaxPreShowComRebinds)
			{
				_preShowRebindLimitReached = true;
				TryCleanComObject();
				Log.WriteError("PPT COM pre-show rebind limit reached, keeping binding dropped for fallback.");
				return true;
			}
			// 下一轮 CheckPowerPointProcess 看到 _app == null 后会重新获取活动对象。
			// 这里只退订旧事件并清字段，不释放 RCW（释放会留下已分离的缓存实例）。
			TryCleanComObject();
			return true;
		}

		private void ResetPreShowRebindState()
		{
			_preShowComRebindCount = 0;
			_preShowRebindLimitReached = false;
		}

		private void ClearEmptyPowerPointProcess()
		{
			try
			{
				// 兜底自愈：IsShowing 卡在 true 时用 COM 的真实放映状态纠正。
				//
				// 故障链（Office + 非自实现批注实测）：放映几分钟后结束放映，
				// 之后每一场放映工具栏都不出现，且 log 里没有任何 COM 异常。
				// 原因是 AppSlideShowBegin 的第一道判断「if (IsShowing) return;」
				// 会把之后每场放映的 ShowBegin 事件静默挡掉；调度层看门狗也因为
				// IsShowing 为 true 而从不降级到别的通道 —— 只能重启进程才恢复。
				//
				// 这里用 COM 查「当前是否真的还有放映窗口」：
				//   没有放映窗口但 IsShowing 仍为 true → 状态卡死，强制复位。
				// 复位后下一轮 ShowBegin 就能正常进入，工具栏重新出现。
				SelfHealStuckShowingState();
				if (!ProcessHelper.HasPowerPointProcess())
				{
					CleanAndListen();
				}
				else if (_app != null && _app.Presentations.Count == 0)
				{
					CleanAndListen();
					if (_app.Caption.ToLower().Contains("wps") || _app.Path.ToLower().Contains("wps") || _app.Path.ToLower().Contains("wpp"))
					{
						ProcessHelper.TryKillWppProcess();
					}
				}
			}
			catch (COMException ex)
			{
				// -2147023174=RPC 服务器不可用；-2146827280=0x80048010 对象不存在。
				// 两者都说明 COM 通道已经失效（放映结束关闭文件后常见），必须断开重监听，
				// 否则僵尸 _app 会让看门狗误判"仍绑定"，既不重连也不切 ROT。
				if (ex.HResult == -2147023174 || ex.HResult == unchecked((int)0x80048010))
				{
					Log.WriteError("PPT COM object gone during idle check, resetting binding: 0x" +
						unchecked((uint)ex.HResult).ToString("X8"));
					CleanAndListen();
				}
			}
			catch (Exception ex2)
			{
				Log.WriteError(ex2.Message);
			}
		}

		/// <summary>
		/// 判断两个放映窗口是不是同一场放映。
		///
		/// 优先比 HWND（同一场的放映窗口 HWND 相同）；拿不到 HWND 时退而比
		/// COM 身份（IUnknown 指针）。两者都拿不到就认为不是同一场——
		/// 宁可多处理一次（AppSlideShowBegin 内有 IsShowing 保护不会重复建工具栏），
		/// 也不能因为误判成同一场而把新一场的 ShowBegin 挡掉。
		/// </summary>
		private static bool AreSameShowWindow(SlideShowWindow left, SlideShowWindow right)
		{
			if (left == null || right == null)
			{
				return false;
			}
			try
			{
				if (ReferenceEquals(left, right))
				{
					return true;
				}
				int leftHwnd = left.HWND;
				int rightHwnd = right.HWND;
				if (leftHwnd != 0 && rightHwnd != 0)
				{
					return leftHwnd == rightHwnd;
				}
			}
			catch (Exception)
			{
				// HWND 取不到（窗口已销毁）→ 落到 COM 身份比较。
			}
			return AreSameComObject(left, right);
		}

		/// <summary>比较两个 COM 对象是否同一个（按 IUnknown 身份）。</summary>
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
			IntPtr leftUnknown = IntPtr.Zero;
			IntPtr rightUnknown = IntPtr.Zero;
			try
			{
				leftUnknown = Marshal.GetIUnknownForObject(left);
				rightUnknown = Marshal.GetIUnknownForObject(right);
				return leftUnknown != IntPtr.Zero && leftUnknown == rightUnknown;
			}
			catch (Exception)
			{
				return false;
			}
			finally
			{
				if (leftUnknown != IntPtr.Zero)
				{
					Marshal.Release(leftUnknown);
				}
				if (rightUnknown != IntPtr.Zero)
				{
					Marshal.Release(rightUnknown);
				}
			}
		}

		/// <summary>
		/// 放映窗口是否还活着（可访问、有放映状态）。
		///
		/// 用来判定「IsShowing 卡在 true」是否属于状态残留：
		/// 窗口为 null、或访问其属性时 COM 报「对象已存在/已分离」，
		/// 都说明这一场放映实际已经结束，标记必须复位。
		/// </summary>
		private static bool IsSlideShowWindowAlive(SlideShowWindow wn)
		{
			if (wn == null)
			{
				return false;
			}
			try
			{
				// 读一个最便宜的状态属性：能读出来说明窗口对象还有效。
				// SlideShowWindow 没有 Active 属性（那是 Presentation 的），
				// 用 View 判断——放映结束后这个访问会抛「对象已销毁」。
				SlideShowView view = wn.View;
				if (view == null)
				{
					return false;
				}
				return true;
			}
			catch (Exception)
			{
				// COM 抛「对象不存在」等 → 窗口已销毁。
				return false;
			}
		}

		/// <summary>
		/// 自愈：IsShowing 卡在 true 但 COM 里已经没有放映窗口时，强制复位放映态。
		///
		/// 触发后必须把 IsShowing / ConfigHelper 都清掉，并补发 ShowEnd 让 UI 收起工具栏；
		/// 否则 AppSlideShowBegin 会一直以「IsShowing 为 true」为由静默 return，
		/// 之后每一场放映都收不到 ShowBegin，工具栏永久消失且无任何日志。
		/// </summary>
		private void SelfHealStuckShowingState()
		{
			if (!IsShowing || _app == null)
			{
				return;
			}
			// 宽限期：刚进入放映时 COM 可能还没建立放映窗口对象，
			// 这时不能误判成「放映已结束」把状态复位掉。
			if (_showingSince != DateTime.MinValue &&
				(DateTime.Now - _showingSince).TotalSeconds < StuckShowingGraceSeconds)
			{
				return;
			}
			int windowCount = 0;
			try
			{
				SlideShowWindows windows = _app.SlideShowWindows;
				windowCount = windows == null ? 0 : windows.Count;
			}
			catch (COMException)
			{
				// COM 已失效：交给外层的 catch 处理断开绑定，不在此处复位。
				return;
			}
			if (windowCount > 0)
			{
				// 确实还在放映，状态正确，不动。
				return;
			}
			Log.WriteError("ShowState self-heal: IsShowing stuck true but no slide show window, resetting.");
			IsShowing = false;
			ConfigHelper.Instance.IsShowing = false;
			_isShowTypeSpeaker = false;
			_showingSince = DateTime.MinValue;
			_slideShowWindow = null;
			Presentation = null;
			// 补发 ShowEnd，让 UI 把工具栏收起来；否则会留下一条「正在放映」的残留状态。
			OnShowEnd();
		}

		private void SetTimerEnable(bool isPowerPointProcessStart)
		{
			if (isPowerPointProcessStart)
			{
				_checkPowerPointTimer.Stop();
				_clearEmptyPowerPointTimer.Start();
			}
			else
			{
				_clearEmptyPowerPointTimer.Stop();
				_checkPowerPointTimer.Interval = TimeSpan.FromMilliseconds(CheckPptRetryInterval);
				if (!_checkPowerPointTimer.IsEnabled)
				{
					_checkPowerPointTimer.Start();
				}
			}
		}

		private void InitializeControl()
		{
			if (_app == null)
			{
				return;
			}
			SlideShowWindows slideShowWindows = _app.SlideShowWindows;
			if (slideShowWindows == null || slideShowWindows.Count <= 0)
			{
				return;
			}
			// 启动时放映可能已经开始，SlideShowBegin 事件已经错过。
			// 旧逻辑首轮对演讲者放映直接 return，只能等用户再开一场；
			// AppSlideShowBegin 内部已按放映类型判断，非演讲者放映不会触发 ShowBegin，
			// 因此这里一律按当前放映窗口补一次初始化。
			//
			// 关键：不要用 IsShowing 标志做前置判断。COM 事件一旦漏掉
			// （ShowEnd 没来 / 订阅被异常吞掉），IsShowing 会永久卡在 true，
			// 而这里正是唯一能靠 COM 真实状态自愈的入口 —— 用标志做判断
			// 会把这条唯一的自救路径也一起锁死，表现为「此后所有放映都不出现
			// 工具栏，只能重启进程」。
			// AppSlideShowBegin 内部已有「IsShowing 为 true 则早退」的保护，
			// 重复补检测不会重复触发 ShowBegin。
			AppSlideShowBegin(slideShowWindows[1]);
		}

		private void CreatePowerPointApplication()
		{
			if (_app != null)
			{
				// 退订旧对象：逐个独立吞异常。
				//
				// 旧写法是四次 RemoveEventHandler 连着排，任一抛异常（比如旧对象已经
				// 变成僵尸，抛 0x80048010「对象不存在」）后面三次就不执行了，
				// 而真正要紧的是下面重新 AddEventHandler —— 那时旧订阅还在、
				// 新订阅没挂，事件状态就乱了。这里保证退订失败不影响后续流程。
				UnhookOne(_app, "SlideShowBegin", new EApplication_SlideShowBeginEventHandler(AppSlideShowBegin));
				UnhookOne(_app, "SlideShowEnd", new EApplication_SlideShowEndEventHandler(OnAppSlideShowEnd));
				UnhookOne(_app, "SlideShowNextSlide", new EApplication_SlideShowNextSlideEventHandler(OnSlideShowNextSlide));
				UnhookOne(_app, "PresentationCloseFinal", new EApplication_PresentationCloseFinalEventHandler(AppOnPresentationCloseFinal));
			}
			// 先挂到局部变量：任何一个 AddEventHandler 被 PPT 忙拒绝时，
			// 字段 _app 必须保持 null，下一轮探测才能重新挂全部事件。
			// 旧逻辑先赋 _app 再逐个订阅，中途失败会永久留下「部分订阅」状态，
			// 之后放映事件再也收不到、且被空 catch 吞掉无任何日志。
			Microsoft.Office.Interop.PowerPoint.Application app =
				(Microsoft.Office.Interop.PowerPoint.Application)Marshal.GetActiveObject("PowerPoint.Application");
			_boundAppPath = app.Path ?? string.Empty;
			PptVersionManager.UpdatePptApplicationInfo(app.Path, app.Version);
			// 四个事件必须全部订阅成功才算绑定完成：缺任何一个都会让
			// 「放映结束」「放映开始」这类事件收不到，状态就此卡死。
			// 任何一个失败都抛出去，让外层把 _app 保持为 null、下一轮重来。
			new ComAwareEventInfo(typeof(EApplication_Event), "SlideShowBegin").AddEventHandler(app, new EApplication_SlideShowBeginEventHandler(AppSlideShowBegin));
			new ComAwareEventInfo(typeof(EApplication_Event), "SlideShowEnd").AddEventHandler(app, new EApplication_SlideShowEndEventHandler(OnAppSlideShowEnd));
			new ComAwareEventInfo(typeof(EApplication_Event), "SlideShowNextSlide").AddEventHandler(app, new EApplication_SlideShowNextSlideEventHandler(OnSlideShowNextSlide));
			new ComAwareEventInfo(typeof(EApplication_Event), "PresentationCloseFinal").AddEventHandler(app, new EApplication_PresentationCloseFinalEventHandler(AppOnPresentationCloseFinal));
			_app = app;
			ConfigHelper.Instance.IsInitApplicationSuccessful = true;
			Log.WriteDebug("PPTApplicationInitialized");
		}

		private void AppOnPresentationCloseFinal(Presentation pres)
		{
			if (_app.Presentations.Count != 0 && _app.Presentations.Count != 1)
			{
				return;
			}
			try
			{
				if (_app.ActivePresentation == pres)
				{
					System.Windows.Application.Current?.Dispatcher.InvokeAsync(CleanAndListen);
				}
			}
			catch (Exception ex)
			{
				Log.WriteDebug(ex.Message);
			}
		}

		private void CleanAndListen()
		{
			TryCleanComObject();
			SetTimerEnable(false);
		}

		private void TryCleanComObject()
		{
			Microsoft.Office.Interop.PowerPoint.Application doomed = _app;
			if (doomed == null)
			{
				return;
			}
			// 先把字段置空再逐个退订/释放：僵尸 COM 对象在 RemoveEventHandler 或
			// ReleaseComObject 时抛「对象不存在」(0x80048010)，旧逻辑在 finally 之前
			// 置 _app=null，异常一抛就永远执行不到，导致失效对象被永久当成"已绑定"，
			// 看门狗不切换、工具栏消失只能重启。这里用 finally 兜底保证字段一定清空。
			_app = null;
			try
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
				// 逐个退订并单独吞异常：僵尸对象上任何一个 RemoveEventHandler 抛
				// 「对象不存在」都不应阻断其余退订和 Release。
				UnhookOne(doomed, "SlideShowBegin", new EApplication_SlideShowBeginEventHandler(AppSlideShowBegin));
				UnhookOne(doomed, "SlideShowEnd", new EApplication_SlideShowEndEventHandler(OnAppSlideShowEnd));
				UnhookOne(doomed, "SlideShowNextSlide", new EApplication_SlideShowNextSlideEventHandler(OnSlideShowNextSlide));
				UnhookOne(doomed, "PresentationCloseFinal", new EApplication_PresentationCloseFinalEventHandler(AppOnPresentationCloseFinal));
				// 注意：这里**不能** Marshal.ReleaseComObject(doomed)。
				//
				// CLR 会按 COM 身份缓存 RCW：Marshal.GetActiveObject("PowerPoint.Application")
				// 对同一个 Application 返回的是同一个缓存 RCW。把它 Release 掉之后，
				// 下一次 GetActiveObject 会取回**已被分离的同一个实例**，访问任何属性都抛
				// 「COM 对象已分离」（0x80010108）→ CreatePowerPointApplication 失败 →
				// 事件订阅不上 → 之后每一场放映都收不到 ShowBegin，
				// 工具栏永久消失且 log 里可能没有 COM 异常（异常类型不匹配被静默吞掉）。
				// 表现就是「只有重启进程才正常」。
				//
				// 退订已经断了事件引用，剩下的 RCW 交给 GC 回收即可。
				// 参考：COM增强通道同样改为不释放（见 c341b14）。
			}
			catch (Exception ex)
			{
				Log.WriteError("TryCleanComObject: " + ex.Message);
			}
			finally
			{
				// 无论退订/释放是否抛异常，都必须清空字段和放映态，
				// 否则看门狗会一直认为 COM 已绑定，永不切 ROT。
				_app = null;
				_boundAppPath = null;
				_slideShowWindow = null;
				ConfigHelper.Instance.IsInitApplicationSuccessful = false;
			}
		}

		private static void UnhookOne(Microsoft.Office.Interop.PowerPoint.Application app, string name, Delegate handler)
		{
			try
			{
				new ComAwareEventInfo(typeof(EApplication_Event), name).RemoveEventHandler(app, handler);
			}
			catch
			{
				// 僵尸对象退订必然抛异常，逐个吞掉以保证其余退订继续。
			}
		}

		private void AppSlideShowBegin(SlideShowWindow wn)
		{
			// COM 事件与启动轮询可能并发/重入；IsShowing 之前的准备工作也要挡住。
			// 自愈：若标记显示仍在放映、但当前已无放映窗口（上一场 ShowEnd 事件丢失，
			// 或初始化异常导致标记卡住），必须清掉，否则此后每场放映都会在这里静默 return，
			// 工具栏永久不出现且无任何日志。
			//
			// 判据放宽到「IsShowing 为 true 但这个放映窗口已经失效」——
			// 只判 wn == null 覆盖不到「wn 非 null 但窗口已销毁」的情况，
			// 而后者正是 Office 放映几分钟后结束放映时出现的形态。
			if (IsShowing && !IsSlideShowWindowAlive(wn))
			{
				Log.WriteError("ShowBegin self-heal: IsShowing stuck true without live window, resetting.");
				IsShowing = false;
				ConfigHelper.Instance.IsShowing = false;
				_isShowTypeSpeaker = false;
			}
			// 早退条件收紧为「IsShowing 为 true 且仍是同一场放映」。
			//
			// 旧写法是「IsShowing 为 true 就 return」，一旦某场放映的 ShowEnd
			// 没送达（事件漏发 / 窗口被异常销毁 / 编辑窗口改页码导致旧放映
			// 静默结束），IsShowing 就永久卡在 true，之后每一场新放映的
			// ShowBegin 都会被这里静默挡掉 —— 工具栏再不出现，且全程无任何
			// COM 异常日志，只能重启进程才恢复。
			//
			// 现在只在「还是同一场放映」时早退（防 COM 事件与启动轮询重复触发）；
			// 换了放映窗口说明是新的一场，必须复位状态后继续处理。
			if (IsShowing && AreSameShowWindow(wn, _slideShowWindow))
			{
				return;
			}
			if (_isHandlingShowBegin)
			{
				return;
			}
			_isHandlingShowBegin = true;
			try
			{
				// COM 事件与启动轮询可能同时命中同一场放映，避免重复触发 ShowBegin。
				if (wn == null || !ConfigHelper.Instance.IsNeedStart())
				{
					return;
				}
				_slideShowWindow = wn;
				if (!CheckMainObject())
				{
					return;
				}
				_isShowTypeSpeaker = PptShowType == PpSlideShowType.ppShowTypeSpeaker;
				ConfigHelper.Instance.IsPptShowTypeSpeaker = _isShowTypeSpeaker;
				if (_isShowTypeSpeaker)
				{
					ShowRangeType = Presentation.SlideShowSettings.RangeType;
					SlidesCount = Presentation.Slides.Count;
					PptFilePath = Presentation.FullName;
				Slides = Presentation.Slides.Cast<Slide>().ToList();
				// 每场放映无条件重置缩略图分析状态：不复用上一场的缩略图。
				// 之前 COM 通道漏掉这一步（其它三通道都有），导致放映新 PPT 时
				// 页码落在上一场范围内仍显示上一场的缩略图。
				PptAnalyzer.ResetForNewShow(PptFilePath);
				// InitPptAnalyzer 已不再做全文件 SHA，缩略图由 AnalyzePpt 延迟到后台全量导出。
				PptAnalyzer.InitPptAnalyzer(PptFilePath);
				IsShowing = true;
				// 记录进入放映的时刻，供「IsShowing 卡住」自愈的宽限期判定使用。
				_showingSince = DateTime.Now;
				// 放映终于初始化成功：清零瞬时错误重试计数、停掉重试定时器。
				ResetShowBeginRetry();
				// 能进入放映说明当前绑定可用，放映前重绑计数一并归零。
				_consecutiveComFailures = 0;
				ResetPreShowRebindState();
				OnShowBegin();
					// 默认走原生翻页：不逐页写 AdvanceOnClick（该批量 COM 写入会撞上
					// PowerPoint 结束/开始放映的忙窗口，触发 0x80010001 拒绝）。
					// 只有代码级开关打开（用自定义手势）时才禁用原生单击换页。
					if (Gesture.UseCustomGesturePageTurn)
					{
						SetSlideAdvanceOnClickProperty(MsoTriState.msoFalse);
					}
					ConfigHelper.Instance.IsShowing = IsShowing;
					SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
					{
						_stopwatch.Restart();
					});
					ConfigHelper.Instance.IsComOk = true;
					Log.WriteDebug("PPTShowBegin");
				}
			}
			catch (Exception arg)
			{
				ConfigHelper.Instance.IsComOk = false;
				// 初始化失败必须把放映态收回，否则下一场放映会被误判为「已放映」。
				IsShowing = false;
				Log.WriteError($"ShowBeginError: {arg}");
				// 瞬时 COM 拒绝（PPT 忙，如读 HWND 时的 0x80010001）：隔 10s 重试一次，
				// 累计到上限仍失败则放弃，避免无限重试；任一次成功会清零计数（见成功分支）。
				// 这样偶发一次 RPC_E_CALL_REJECTED 不会再让整场放映的工具栏永久消失。
				if (SyntacticSugar.IsTransientComException(arg) && wn != null)
				{
					ScheduleShowBeginRetry(wn);
				}
			}
			finally
			{
				_isHandlingShowBegin = false;
			}
		}

		/// <summary>安排一次延时重试放映初始化；超过上限则放弃。DispatcherTimer 只能在 UI 线程操作。</summary>
		private void ScheduleShowBeginRetry(SlideShowWindow wn)
		{
			Dispatcher dispatcher = System.Windows.Application.Current != null
				? System.Windows.Application.Current.Dispatcher
				: Dispatcher.CurrentDispatcher;
			if (!dispatcher.CheckAccess())
			{
				dispatcher.BeginInvoke(new Action(() => ScheduleShowBeginRetry(wn)));
				return;
			}
			if (_showBeginRetryCount >= ShowBeginMaxRetryCount)
			{
				Log.WriteError("ShowBegin retry limit reached (" + ShowBeginMaxRetryCount + "), giving up this show.");
				return;
			}
			_showBeginRetryCount++;
			if (_showBeginRetryTimer == null)
			{
				_showBeginRetryTimer = new DispatcherTimer();
				_showBeginRetryTimer.Tick += (object s, EventArgs e) =>
				{
					_showBeginRetryTimer.Stop();
					SyntacticSugar.TryCatchAction(() => AppSlideShowBegin(wn));
				};
			}
			_showBeginRetryTimer.Interval = TimeSpan.FromSeconds(ShowBeginRetryIntervalSeconds);
			_showBeginRetryTimer.Start();
		}

		/// <summary>放映初始化成功后清零重试计数并停止重试定时器。</summary>
		private void ResetShowBeginRetry()
		{
			Dispatcher dispatcher = System.Windows.Application.Current != null
				? System.Windows.Application.Current.Dispatcher
				: Dispatcher.CurrentDispatcher;
			if (!dispatcher.CheckAccess())
			{
				dispatcher.BeginInvoke(new Action(ResetShowBeginRetry));
				return;
			}
			_showBeginRetryCount = 0;
			if (_showBeginRetryTimer != null)
			{
				_showBeginRetryTimer.Stop();
			}
		}

		private void OnAppSlideShowEnd(Presentation pres)
		{
			// 默认走原生翻页：放映结束时不做 AdvanceOnClick 逐页批量写回（那是
			// 每场结束刷 0x80010001 的主要来源）。仅用自定义手势时才需要恢复原生换页。
			if (Gesture.UseCustomGesturePageTurn)
			{
				SetSlideAdvanceOnClickProperty(MsoTriState.msoTrue);
			}
			SyntacticSugar.TryCatchAction(() =>
			{
				// IsShowing 必须无条件复位：只按 _isShowTypeSpeaker 判断会在放映类型
				// 误判时留下卡死的 true，导致后续放映全被 AppSlideShowBegin 静默挡掉。
				bool wasShowing = IsShowing;
				IsShowing = false;
				ConfigHelper.Instance.IsShowing = false;
				_showingSince = DateTime.MinValue;
				if (_isShowTypeSpeaker)
				{
					PptAnalyzer.StopAnalyzeAllAsyn();
					SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
					{
						_stopwatch.Stop();
					});
					_isShowTypeSpeaker = false;
					OnShowEnd();
					Log.WriteDebug("PPTShowEnd");
				}
				else if (wasShowing)
				{
					// 非演讲者放映也要通知 UI 收起工具栏，避免状态残留。
					OnShowEnd();
					Log.WriteDebug("PPTShowEnd (non-speaker)");
				}
			});
		}

		private void OnSlideShowNextSlide(SlideShowWindow wn)
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				if (_isShowTypeSpeaker)
				{
					SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
					{
						_stopwatch.Restart();
					});
					OnNextSlide();
				}
			});
		}
	}
}
