using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Office.Interop.PowerPoint;

namespace PPTServiceUltra
{
	public static class PptAnalyzer
	{
		private static bool _turn;

		private static int _count;

		private static string _md5;

		private static Thread _thread;

		public static bool IsBreakExport;

		private static int _waitTime = 999;

		private static bool _isAnalyzingAll;

		private static bool _isBreakExportAsync;

		public static string ThumbnailFilePath;

		public static double ThumbnailRate = 1.7;

		private static int _thumbnailWidth = 960;

		private static int _thumbnailHeight = 540;

		public static int CurrentShowPosition = 1;

		public static AnalyzeRate CurrentAnalyzeRate;

		public static readonly string JpgSuffix = ".jpg";

		public static readonly string FilterName = "*.jpg";

		private static readonly object AnalyzeLocker = new object();

		/// <summary>
		/// 强制 GC 的页数阈值。
		///
		/// GC.Collect() + GC.WaitForPendingFinalizers() 是**阻塞式全 GC**：
		/// 会挂起进程里所有线程（包括 WPF 的 UI 线程），直到所有终结器跑完。
		/// AnalyzeAsync 逐页导出缩略图时每页都会走一次 PptExportRangeImage，
		/// 原来在它的 finally 里无条件 GC，于是「打开 N 页的 PPT」= **N 次全 GC**，
		/// 表现为工具栏与设置窗口反复卡死（页数越多越明显）。
		/// 改成累计到阈值才 GC 一次，N 页只触发 N/16 次。
		/// </summary>
		private const int GcPageThreshold = 16;

		/// <summary>距上次强制 GC 已导出的页数。</summary>
		private static int _pagesSinceLastGc;

		public static Dictionary<int, string> AnalyzedIndexAndThumbnailFilePathDictionary = new Dictionary<int, string>();

		private static readonly Dictionary<string, string> ThumbnailFilePathDictionary = new Dictionary<string, string>();

		private static readonly Dictionary<string, string> AnalyzeFinishedFilePathDictionary = new Dictionary<string, string>();

		private static readonly Dictionary<string, string> AnalyzeFinishedThumbnailPathDictionary = new Dictionary<string, string>();

		private static readonly Dictionary<string, Dictionary<int, string>> PptMd5AndAnalyzedIndexDictionary = new Dictionary<string, Dictionary<int, string>>();

		public static bool IsAnalyzeAllAsyncRunning
		{
			get
			{
				if (_thread != null)
				{
					return _thread.IsAlive;
				}
				return false;
			}
		}

		public static void StartAnalyzeAllAsync(AnalyzeRate rate)
		{
			if (!IsAnalyzeOver() && !_isAnalyzingAll)
			{
				if (!IsAnalyzeAllAsyncRunning && PptOperator.Instance.IsShowing)
				{
					_thread = new Thread(AnalyzeAsync)
					{
						IsBackground = true
					};
					_isBreakExportAsync = false;
					_thread.Start();
				}
				CurrentAnalyzeRate = rate;
				switch (CurrentAnalyzeRate)
				{
				case AnalyzeRate.Highest:
					// 不能是 0：WPS 的 Slide.Export 是在 WPS 进程内**同步渲染**的，
					// 会和放映渲染抢 WPS 主线程。完全不等待时导出线程会连续不断地
					// 让 WPS 渲染每一页，表现为「WPS 放映时打开页数多的 PPT 就卡住」，
					// 而同样的操作在 Office 下不卡（Office 的导出走独立渲染路径）。
					// 给一个最小间隔，让 WPS 的放映渲染有机会插进来。
					_waitTime = 30;
					break;
				case AnalyzeRate.Middle:
					_waitTime = 333;
					break;
				case AnalyzeRate.Lowest:
					_waitTime = 999;
					break;
				}
			}
		}

		public static void StopAnalyzeAllAsyn()
		{
			if (IsAnalyzeAllAsyncRunning)
			{
				_isBreakExportAsync = true;
			}
		}

		/// <summary>
		/// 只导出「当前可视区域附近」的缩略图（后台线程，不阻塞 UI）。
		///
		/// 用户反馈：196 页 PPT 点开缩略图面板就卡。根因是面板展开时调
		/// StartAnalyzeAllAsync(Highest) 全量导出 196 页（30ms×196≈6 秒持续
		/// 抢演示程序主线程，WPS 的 Slide.Export 是同步渲染，两个程序都卡）。
		///
		/// 改为用户建议的「只渲染看得到的」：只导出 center±range 范围的页，
		/// 滚动到新区域时再补导。范围外保持占位图，直到滚到那里。
		/// 防重入：已有导出线程在跑时忽略新请求（范围会由下一次 tick 再带上）。
		/// </summary>
		public static void EnsureThumbnailsInRange(int center, int range)
		{
			if (!PptOperator.Instance.IsShowing)
			{
				return;
			}
			// 二维码分享会调 PptExportAllImages 全量导出并置该标志，
			// 此时不要启动按需导出抢 AnalyzeLocker / 演示程序主线程。
			if (_isBreakExportAsync || _isAnalyzingAll)
			{
				return;
			}
			lock (AnalyzeLocker)
			{
				// 已有后台导出在跑就不重复起线程。
				if (_thread != null && _thread.IsAlive)
				{
					return;
				}
				_thread = new Thread(() =>
				{
					try
					{
						PptExportRangeImage(PptOperator.Instance.PptFilePath, null, center, range);
						UpdateListBoxItem();
					}
					catch (Exception ex)
					{
						Log.WriteDebug("EnsureThumbnailsInRange failed: " + ex.Message);
					}
				})
				{
					IsBackground = true
				};
				_thread.Start();
			}
		}

		public static bool SeewoLinkRequest(int startIndex, int range = 4)
		{
			if (startIndex + range < 1 || startIndex - range > PptOperator.Instance.SlidesCount)
			{
				return false;
			}
			StopAnalyzeAllAsyn();
			bool result = PptExportRangeImage(PptOperator.Instance.PptFilePath, null, startIndex, range);
			CurrentShowPosition = startIndex;
			return result;
		}

		private static void AnalyzeAsync()
		{
			if (IsAnalyzeOver())
			{
				return;
			}
			while (!IsAnalyzeOver() && !_isBreakExportAsync && PptOperator.Instance.IsShowing)
			{
				bool flag = true;
				if (_turn)
				{
					for (int num = CurrentShowPosition; num >= 1; num--)
					{
						if (!AnalyzedIndexAndThumbnailFilePathDictionary.ContainsKey(num))
						{
							flag = PptExportRangeImage(PptOperator.Instance.PptFilePath, null, num, 0);
							break;
						}
					}
				}
				else
				{
					for (int i = CurrentShowPosition; i <= PptOperator.Instance.SlidesCount; i++)
					{
						if (!AnalyzedIndexAndThumbnailFilePathDictionary.ContainsKey(i))
						{
							flag = PptExportRangeImage(PptOperator.Instance.PptFilePath, null, i, 0);
							break;
						}
					}
				}
				if (!flag)
				{
					break;
				}
				_count++;
				if (_count > 5)
				{
					_count = 0;
					UpdateListBoxItem();
				}
				Thread.Sleep(_waitTime);
				_turn = !_turn;
			}
			UpdateListBoxItem();
		}

		public static void InitPptAnalyzer(string pptFilePath)
		{
			List<string> imageFiles;
			FindAlreadyAnalyzedFiles(pptFilePath, out imageFiles);
			CreateOrGetAnalyzedIndexList();
			CreateOrGetThumbnailFilePath();
			// 尺寸比例按本场幻灯片算。COM 刚起来时 Slides 可能还没就绪，
			// 那时置不上 ready，由 RetryThumbnailSize 每轮补算（可重试）。
			Slide first = PptOperator.Instance.Slides.FirstOrDefault();
			if (first != null)
			{
				SetThumbnailSize(first);
				_thumbnailSizeReady = true;
			}
		}

		/// <summary>
		/// 开始一场新的放映：清掉上一场遗留的「已导出页」记录，让缩略图**重新导出**。
		///
		/// 为什么要重新导出：PPT 可能被编辑过（改完保存再放映），
		/// 同一份文件路径的内容已经变了，但缓存字典是按 MD5/路径记的，
		/// 直接复用会把**上一场的旧缩略图**显示出来。
		///
		/// 只清「已导出页」记录与完成标记，**保留**缩略图目录本身
		/// （目录按 MD5 分，重建会丢磁盘缓存），导出时直接覆盖同名文件。
		/// </summary>
		public static void ResetForNewShow(string pptFilePath)
		{
			try
			{
				// 用户要求：**每放映一次就重新读取缩略图，不管是不是同一个文件、
				// 不管文件有没有保存**。所以不能靠 MD5/路径判断"是否复用缓存"，
				// 而是每场放映都无条件清空分析状态、强制走一次导出。
				//
				// 之前用 md5 精确清缓存，md5 取不到（文件没保存/临时文件）时直接 return，
				// 会残留上一场缩略图 —— 正是用户报的问题。
				//
				// 清空「已导出页」索引：否则 IsAnalyzeOver() 立刻为 true，
				// 导出线程判定已完成、一页都不导。
				AnalyzedIndexAndThumbnailFilePathDictionary.Clear();
				PptMd5AndAnalyzedIndexDictionary.Clear();
				ThumbnailFilePathDictionary.Clear();
				// 清掉「已完成」标记：FindAlreadyAnalyzedFiles 因此返回 false，
				// AnalyzePpt 走重新导出分支，不复用上一场成品图。
				AnalyzeFinishedFilePathDictionary.Clear();
				AnalyzeFinishedThumbnailPathDictionary.Clear();
				_md5 = null;
				// 尺寸比例要按本次放映的幻灯片重算。
				ResetThumbnailSizeState();
			}
			catch (Exception ex)
			{
				Log.WriteError("Reset analyzer for new show failed: " + ex.Message);
			}
		}

		/// <summary>
		/// 重试补算缩略图尺寸。
		///
		/// InitPptAnalyzer 里 SetThumbnailSize 依赖 PptOperator.Instance.Slides，
		/// 而 COM 刚起来时页码/Slides 常常还没就绪（用户实测过这个延迟）：
		/// 那时 Slides 为空 → 缩略图比例算不出来（仍是默认 1.7）→
		/// 导出的缩略图尺寸与幻灯片实际比例不符，表现为「缩略图无法正常获取」。
		///
		/// 所以这里做成**可重试**：比例没算对时，每轮轮询都可以再试一次，
		/// 直到拿到正确的宽高比为止。
		/// 不能做成「只试一次」——COM 延迟时那一次会永久失败。
		/// </summary>
		public static void RetryThumbnailSize()
		{
			try
			{
				if (_thumbnailSizeReady)
				{
					return;
				}
				Slide slide = PptOperator.Instance.Slides.FirstOrDefault();
				if (slide == null)
				{
					// COM 还没就绪，下轮再试。
					return;
				}
				SetThumbnailSize(slide);
				_thumbnailSizeReady = true;
			}
			catch
			{
				// 取不到就下轮再试。
			}
		}

		/// <summary>缩略图尺寸（比例）是否已按实际幻灯片算好。</summary>
		private static bool _thumbnailSizeReady;

		/// <summary>每场放映开始时重置「尺寸已就绪」标记，让它能按新的幻灯片重新计算。</summary>
		public static void ResetThumbnailSizeState()
		{
			_thumbnailSizeReady = false;
		}

		private static void UpdateListBoxItem()
		{
			SyntacticSugar.TryCatchAction(() =>
			{
				SyntacticSugar.CurrentDispatcherBeginInvoke(() =>
				{
					string[] array = new string[PptOperator.Instance.SlidesCount];
					foreach (KeyValuePair<int, string> item in AnalyzedIndexAndThumbnailFilePathDictionary)
					{
						int num = item.Key - 1;
						if (num >= 0 && num <= array.Length - 1)
						{
							array[num] = item.Value;
						}
					}
					ViewHelper.MainWindow.UpdateListBoxItem(array.ToList());
				});
			});
		}

		public static void PptExportAllImages(string pptFilePath, Action<double> exportProgress, out List<string> imageFiles)
		{
			lock (AnalyzeLocker)
			{
				_isAnalyzingAll = true;
				IsBreakExport = false;
				imageFiles = new List<string>();
				StopAnalyzeAllAsyn();
				try
				{
					// ROT 通道拿不到强类型 Slide 列表，按页数逐页走通道自身的后期绑定导出。
					IList<Slide> availableSlides = PptOperator.Instance.Slides;
					int total = PptOperator.Instance.SlidesCount;
					for (int index = 1; index <= total; index++)
					{
						if (IsBreakExport)
						{
							break;
						}
						if (AnalyzedIndexAndThumbnailFilePathDictionary.ContainsKey(index))
						{
							imageFiles.Add(AnalyzedIndexAndThumbnailFilePathDictionary[index]);
							continue;
						}
						string text = Path.Combine(ThumbnailFilePath, index + JpgSuffix);
						string usedPath;
						if (!ExportOneThumbnail(index, text, out usedPath))
						{
							continue;
						}
						imageFiles.Add(usedPath);
						AnalyzedIndexAndThumbnailFilePathDictionary.Add(index, usedPath);
						exportProgress?.Invoke((double)index / (double)total);
					}
					UpdateListBoxItem();
					if (IsBreakExport)
					{
						imageFiles = new List<string>();
						_isAnalyzingAll = false;
						IsBreakExport = false;
						return;
					}
					AddInfoToDictionary(pptFilePath);
					imageFiles = imageFiles.OrderBy((string x) => Convert.ToInt32(Path.GetFileNameWithoutExtension(x))).ToList();
					exportProgress?.Invoke(1.0);
				}
				catch (Exception)
				{
					imageFiles = new List<string>();
				}
finally
			{
				IsBreakExport = false;
				_isAnalyzingAll = false;
				// 整批导出结束，做一次全 GC 收尾即可（不是每页都做）。
				_pagesSinceLastGc = 0;
				GarbageCollection.Collect();
			}
		}
		}

		/// <summary>
		/// 累计导出的页数达到阈值时才做一次阻塞式全 GC。
		/// 见 GcPageThreshold 的说明：每页一次全 GC 会反复冻结 UI 线程，
		/// 表现为页数越多、工具栏与设置窗口越卡。
		/// </summary>
		private static void CollectGarbageIfNeeded()
		{
			_pagesSinceLastGc++;
			if (_pagesSinceLastGc < GcPageThreshold)
			{
				return;
			}
			_pagesSinceLastGc = 0;
			GarbageCollection.Collect();
		}

		public static bool PptExportRangeImage(string pptFilePath, Action<double> exportProgress, int startIndex, int range = 4)
		{
			lock (AnalyzeLocker)
			{
				int slidesCount = PptOperator.Instance.SlidesCount;
				int num = startIndex - range;
				int num2 = startIndex + range;
				if (num <= 0)
				{
					num2 -= num - 1;
				}
				if (num2 > slidesCount)
				{
					num -= num2 - slidesCount;
				}
				if (num2 < num)
				{
					return false;
				}
				if (num < 1)
				{
					num = 1;
				}
				if (num2 > slidesCount)
				{
					num2 = slidesCount;
				}
				try
				{
					for (int slideIndex = num; slideIndex <= num2; slideIndex++)
					{
						if (AnalyzedIndexAndThumbnailFilePathDictionary.ContainsKey(slideIndex))
						{
							continue;
						}
						string text = Path.Combine(ThumbnailFilePath, slideIndex + JpgSuffix);
						string usedPath;
						if (ExportOneThumbnail(slideIndex, text, out usedPath))
						{
							AnalyzedIndexAndThumbnailFilePathDictionary.Add(slideIndex, usedPath);
						}
						exportProgress?.Invoke((double)(slideIndex - num + 1) / ((double)(num2 - num + 1)));
					}
					AddInfoToDictionary(pptFilePath);
					exportProgress?.Invoke(1.0);
				}
				catch (Exception)
				{
					return false;
				}
finally
			{
				// 逐页导出时不能每页都做阻塞式全 GC（会冻结 UI 线程），
				// 改成累计到阈值才做一次。
				CollectGarbageIfNeeded();
			}
			return true;
			}
		}

		/// <summary>
		/// 导出单页缩略图：优先走当前通道的后期绑定导出（ROT 通道的 COM 对象
		/// 无法强转成 Slide 接口），失败再回退到强类型 Slide.Export。
		/// </summary>
		private static bool ExportOneThumbnail(int slideIndex, string filePath, out string usedPath)
		{
			usedPath = filePath;
			if (PptOperator.Instance.ExportThumbnail(slideIndex, filePath, _thumbnailWidth, _thumbnailHeight))
			{
				return true;
			}
			IList<Slide> slides = PptOperator.Instance.Slides;
			int position = slideIndex - 1;
			if (slides == null || position < 0 || position >= slides.Count || slides[position] == null)
			{
				return false;
			}
			try
			{
				slides[position].Export(filePath, JpgSuffix, _thumbnailWidth, _thumbnailHeight);
				return File.Exists(filePath);
			}
			catch
			{
				return false;
			}
		}

		private static void SetThumbnailSize(Slide slide)
		{
			if (slide != null)
			{
				ThumbnailRate = slide.Master.Width / slide.Master.Height;
				_thumbnailWidth = Convert.ToInt32((double)_thumbnailHeight * ThumbnailRate);
			}
		}

		private static bool IsAnalyzeOver()
		{
			return AnalyzedIndexAndThumbnailFilePathDictionary.Count == PptOperator.Instance.SlidesCount;
		}

		private static void AddInfoToDictionary(string pptFilePath)
		{
			if (!string.IsNullOrEmpty(_md5) && IsAnalyzeOver())
			{
				if (!AnalyzeFinishedFilePathDictionary.ContainsKey(_md5))
				{
					AnalyzeFinishedFilePathDictionary.Add(_md5, pptFilePath);
				}
				if (!AnalyzeFinishedThumbnailPathDictionary.ContainsKey(_md5))
				{
					AnalyzeFinishedThumbnailPathDictionary.Add(_md5, ThumbnailFilePath);
				}
			}
		}

		private static void CreateOrGetThumbnailFilePath()
		{
			if (string.IsNullOrEmpty(_md5))
			{
				ThumbnailFilePath = Path.Combine(AppPath.TemPath(), Guid.NewGuid().ToString());
				if (!Directory.Exists(ThumbnailFilePath))
				{
					Directory.CreateDirectory(ThumbnailFilePath);
				}
			}
			else if (!ThumbnailFilePathDictionary.ContainsKey(_md5))
			{
				ThumbnailFilePath = Path.Combine(AppPath.TemPath(), Guid.NewGuid().ToString());
				if (!Directory.Exists(ThumbnailFilePath))
				{
					Directory.CreateDirectory(ThumbnailFilePath);
				}
				// 用索引器赋值代替 Add：快速连续放映（ShowBegin 重入）时两个线程可能
				// 同时通过 ContainsKey 检查，Add 会抛「已添加了具有相同键的项」。
				ThumbnailFilePathDictionary[_md5] = ThumbnailFilePath;
			}
			else
			{
				string value;
				ThumbnailFilePathDictionary.TryGetValue(_md5, out value);
				ThumbnailFilePath = value;
			}
		}

		private static void CreateOrGetAnalyzedIndexList()
		{
			if (string.IsNullOrEmpty(_md5))
			{
				AnalyzedIndexAndThumbnailFilePathDictionary = new Dictionary<int, string>();
			}
			else if (!PptMd5AndAnalyzedIndexDictionary.ContainsKey(_md5))
			{
				AnalyzedIndexAndThumbnailFilePathDictionary = new Dictionary<int, string>();
				PptMd5AndAnalyzedIndexDictionary.Add(_md5, AnalyzedIndexAndThumbnailFilePathDictionary);
			}
			else
			{
				Dictionary<int, string> value;
				PptMd5AndAnalyzedIndexDictionary.TryGetValue(_md5, out value);
				AnalyzedIndexAndThumbnailFilePathDictionary = value;
			}
		}

		public static bool FindAlreadyAnalyzedFiles(string filePath, out List<string> imageFiles)
		{
			try
			{
				imageFiles = new List<string>();
				if (!RegexHelper.IsLocalPath(filePath))
				{
					_md5 = null;
					return false;
				}
				if (!File.Exists(filePath) && AnalyzeFinishedFilePathDictionary.ContainsValue(filePath))
				{
					_md5 = AnalyzeFinishedFilePathDictionary.FirstOrDefault((KeyValuePair<string, string> d) => d.Value == filePath).Key;
				}
				else if (File.Exists(filePath))
				{
					_md5 = Md5SecurityUtility.GetShaFromFile(filePath);
				}
				if (string.IsNullOrEmpty(_md5))
				{
					return false;
				}
				string text = (AnalyzeFinishedThumbnailPathDictionary.ContainsKey(_md5) ? AnalyzeFinishedThumbnailPathDictionary.FirstOrDefault((KeyValuePair<string, string> d) => d.Key == _md5).Value : null);
				if (text == null)
				{
					return false;
				}
				DirectoryInfo directoryInfo = new DirectoryInfo(text);
				if (directoryInfo.GetFiles(FilterName).Any())
				{
					imageFiles.AddRange((from imageFile in directoryInfo.GetFiles(FilterName)
						orderby Convert.ToInt32(Path.GetFileNameWithoutExtension(imageFile.Name))
						select imageFile.FullName).ToList());
					ThumbnailFilePath = text;
					return true;
				}
				return false;
			}
			catch (Exception ex)
			{
				imageFiles = new List<string>();
				Log.WriteError(ex.ToString());
				return false;
			}
		}
	}
}
