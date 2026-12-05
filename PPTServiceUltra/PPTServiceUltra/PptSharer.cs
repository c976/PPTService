using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using PPTServiceUltra.Core.Windows;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
	public static class PptSharer
	{
		public static bool IsCancelShare;

		private static bool _isAddExportTime;

		public static CancellationTokenSource CancellationTokenSource;

		private static readonly Dictionary<string, string> PptMd5AndQrFilePathDictionary = new Dictionary<string, string>();

		// 二维码上传实现位于可选插件 PPTServiceUltra.NetShared.dll。这里只用反射调用，
		// 主程序对它没有编译期引用；DLL 不存在时仅二维码功能不可用。
		private const string QrServiceTypeName = "PPTServiceUltra.NetShared.QrShareService, PPTServiceUltra.NetShared";

		private static bool TryPublishQr(IList<string> imageFiles, string title, double scale,
			CancellationToken cancellationToken, Action<double> progressChanged, out string url)
		{
			url = string.Empty;
			try
			{
				Type serviceType = Type.GetType(QrServiceTypeName, false);
				if (serviceType == null)
				{
					Log.WriteError("QrShareService type not found: " + QrServiceTypeName);
					return false;
				}
				MethodInfo publish = serviceType.GetMethod("Publish", BindingFlags.Public | BindingFlags.Static);
				if (publish == null)
				{
					Log.WriteError("QrShareService.Publish method not found");
					return false;
				}
				object[] args = { imageFiles, title, scale, cancellationToken, progressChanged, url };
				bool result = (bool)publish.Invoke(null, args);
				url = args[5] as string ?? string.Empty;
				if (!result)
				{
					// 上传阶段失败（网络/服务端）。写日志以便区分「网络问题」与其它原因。
					Log.WriteError("QrShareService.Publish returned false, url=" + url);
				}
				return result;
			}
			catch (Exception ex)
			{
				// 插件版本不匹配 / 加载失败都退化为「二维码不可用」，绝不影响放映。
				// 但必须写日志：否则与「网络失败」完全无法区分。
				Log.WriteError("QrShareService.Publish exception: " + ex);
				return false;
			}
		}

		public static void Share(string pptFilePath)
		{
			IsCancelShare = false;
			_isAddExportTime = false;
			SyntacticSugar.TryCatchAction(() =>
			{
				ViewHelper.StopMainWindowUpdateTimerAndMouseGesture();
				if (RegexHelper.IsLocalPath(pptFilePath) && File.Exists(pptFilePath))
				{
					string md5 = Md5SecurityUtility.GetShaFromFile(pptFilePath);
					if (PptMd5AndQrFilePathDictionary.ContainsKey(md5))
					{
						string value = PptMd5AndQrFilePathDictionary.FirstOrDefault((KeyValuePair<string, string> d) => d.Key == md5).Value;
						if (File.Exists(value))
						{
							FridayReporter.ReportEventImmediately(EventID.BottomRegionShare, "ShowExistentQrImage");
							QrWindow qrWindow = new QrWindow(value);
							qrWindow.Owner = ViewHelper.MainWindow;
							qrWindow.ShowDialog();
							return;
						}
					}
				}
				if (!NetworkHelper.IsNetworkConnect)
				{
					FridayReporter.ReportEventImmediately(EventID.BottomRegionShare, "NetwrokIsNotConnect");
					MessageWindow messageWindow = new MessageWindow("无网络连接，无法创建二维码");
					messageWindow.Owner = ViewHelper.MainWindow;
					messageWindow.ShowDialog();
				}
				else
				{
					LycheeShare(pptFilePath);
				}
			}, ViewHelper.BeginMainWindowUpdateTimerAndMouseGesture);
		}

		private static void LycheeShare(string pptFilePath)
		{
			LoadingScreen<LoadingView>.Current.Show(new Rect
			{
				X = ViewHelper.MainWindow.Left,
				Y = ViewHelper.MainWindow.Top,
				Width = ViewHelper.MainWindow.Width,
				Height = ViewHelper.MainWindow.Height
			});
			LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
			{
				loadingView.Start();
				loadingView.Tip = "创建二维码中...";
				loadingView.CancelAction = Cancel;
			});
			List<string> imageFiles;
			if (!PptAnalyzer.FindAlreadyAnalyzedFiles(pptFilePath, out imageFiles))
			{
				PptAnalyzer.PptExportAllImages(pptFilePath, (double progress) =>
				{
					LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
					{
						_isAddExportTime = true;
						loadingView.Progress = Convert.ToInt32(progress * 30.0);
					});
				}, out imageFiles);
			}
			if (!imageFiles.Any())
			{
				LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
				{
					loadingView.Continue();
					LoadingScreen<LoadingView>.Current.Hide();
				});
				if (IsCancelShare)
				{
					WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
					return;
				}
				FridayReporter.ReportEventImmediately(EventID.BottomRegionShare, "NoPicture");
				MessageWindow messageWindow = new MessageWindow("图片解析出错，无法创建二维码");
				messageWindow.Owner = ViewHelper.MainWindow;
				messageWindow.ShowDialog();
				WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
				return;
			}
			CancellationTokenSource = new CancellationTokenSource();
			try
			{
				string url;
				string title = Path.GetFileName(pptFilePath);
				double scale = PptAnalyzer.ThumbnailRate;
				CancellationToken token = CancellationTokenSource.Token;
				// 上传前就启用现代 TLS：ServicePointManager 是**进程级**设置，
				// 主程序与 NetShared 插件同进程，这里设了插件的上传也一并受益，
				// 避免「上传用一套协议、下载用另一套」的错配。
				EnsureModernTls();
				Action<double> progressChanged = (double progress) =>
				{
					LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
					{
						loadingView.Progress = Convert.ToInt32(_isAddExportTime ? (30.0 + progress * 70.0) : (progress * 100.0));
					});
				};
				if (!TryPublishQr(imageFiles, title, scale, token, progressChanged, out url))
				{
					string message = Type.GetType(QrServiceTypeName, false) == null
						? "二维码组件缺失，无法创建二维码"
						: "网络开小差，无法创建二维码";
					AfterShareFailedDo(message);
					return;
				}
				AfterShareSuccessfullyDo(pptFilePath, url);
			}
			catch (Exception ex)
			{
				// 这里兜住的是「上传成功之后的本地处理」失败（下载二维码 PNG 等）。
				// 进度条已经走到尽头 = 上传已成功，提示「网络开小差」会把人引向查网络，
				// 所以这里必须带上真实异常，并换一句准确的文案。
				Log.WriteError("Share failed after upload: " + ex);
				AfterShareFailedDo("二维码创建失败，请重试");
			}
		}

		/// <summary>
		/// 显式启用现代 TLS 协议版本。
		///
		/// .NET Framework 4.x 的默认安全协议里没有 TLS 1.2，
		/// 对接要求 TLS 1.2+ 的服务器时，老的 WebClient 会直接抛
		/// 「请求被中止: 未能创建 SSL/TLS 安全通道」。
		/// （上传走 NetShared 插件、下载走这里的 WebClient，
		///  两边协议栈不一致，就会出现「上传成功但下载失败」。）
		///
		/// 这里用 |= 累加而不是直接赋值，保留系统已有的其它协议。
		/// TLS 1.3 只在 .NET Framework 4.8 起支持，低版本枚举里没有，
		/// 故按数值 12288 追加（SecurityProtocolType.Tls13 = 12288）。
		/// </summary>
		private static void EnsureModernTls()
		{
			try
			{
				const SecurityProtocolType tls13 = (SecurityProtocolType)12288;
				ServicePointManager.SecurityProtocol |=
					SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | tls13;
			}
			catch (Exception ex)
			{
				// 协议设置失败不致命：让后面的下载按默认行为走，
				// 真失败时已有 try/catch 记录与提示。
				Log.WriteError("Enable modern TLS failed: " + ex);
			}
		}

		private static void AfterShareSuccessfullyDo(string pptFilePath, string url)
		{
			string qrFilePath = Path.Combine(AppPath.TemPath(), Guid.NewGuid().ToString() + ".png");
			if (!string.IsNullOrEmpty(url))
			{
				// 下载二维码 PNG：失败要单独报，不能让它冒到外层 catch-all
				// 变成「网络开小差」（此时上传其实已经成功了）。
				//
				// SSL/TLS：.NET Framework 4.x 默认协商不出 TLS 1.2，
				// 服务器要求 TLS 1.2+ 时会抛「未能创建 SSL/TLS 安全通道」。
				// 上传（NetShared 插件）能成功而这里失败，正是因为插件里
				// 走的是 HttpClient/新协议栈，而这里用的是老 WebClient。
				// 显式启用 TLS 1.2/1.3 后两者协议一致。
				EnsureModernTls();
				try
				{
					using (WebClient client = new WebClient())
					{
						client.DownloadFile(url, qrFilePath);
					}
				}
				catch (Exception ex)
				{
					Log.WriteError("Download qr png failed: " + ex);
					AfterShareFailedDo("二维码图片下载失败，请重试");
					return;
				}
				// 下载下来但内容不是图片（服务器返回了错误页）也算失败。
				try
				{
					byte[] head = new byte[8];
					using (FileStream stream = File.OpenRead(qrFilePath))
					{
						if (stream.Read(head, 0, head.Length) < 8 ||
							head[0] != 0x89 || head[1] != 0x50 || head[2] != 0x4E || head[3] != 0x47)
						{
							Log.WriteError("Downloaded qr file is not a png: " + qrFilePath);
							AfterShareFailedDo("二维码图片下载失败，请重试");
							return;
						}
					}
				}
				catch (Exception ex)
				{
					Log.WriteError("Verify qr png failed: " + ex);
					AfterShareFailedDo("二维码图片下载失败，请重试");
					return;
				}
			}
			LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
			{
				loadingView.PushFrame();
				LoadingScreen<LoadingView>.Current.Hide();
				SyntacticSugar.CurrentDispatcherInvoke(() =>
				{
					if (!string.IsNullOrEmpty(qrFilePath) && File.Exists(qrFilePath))
					{
						FridayReporter.ReportEventImmediately(EventID.BottomRegionShare, "Success");
						SyntacticSugar.TryCatchAction(() =>
						{
							ViewHelper.StopMainWindowUpdateTimerAndMouseGesture();
							QrWindow qrWindow = new QrWindow(qrFilePath)
							{
								Owner = ViewHelper.MainWindow
							};
							if (RegexHelper.IsLocalPath(pptFilePath) && File.Exists(pptFilePath))
							{
								string shaFromFile = Md5SecurityUtility.GetShaFromFile(pptFilePath);
								PptMd5AndQrFilePathDictionary.Add(shaFromFile, qrFilePath);
							}
							qrWindow.ShowDialog();
						}, ViewHelper.BeginMainWindowUpdateTimerAndMouseGesture);
					}
				});
			});
		}

		private static void AfterShareFailedDo(string message = "网络开小差，无法创建二维码")
		{
			WindowsApi.SetForegroundWindow(PptOperator.Instance.SlideShowWindowIntPtr);
			if (IsCancelShare)
			{
				return;
			}
			FridayReporter.ReportEventImmediately(EventID.BottomRegionShare, "Failed");
			LoadingScreen<LoadingView>.Current.UsingLoadingThread((LoadingView loadingView) =>
			{
				loadingView.Continue();
				LoadingScreen<LoadingView>.Current.Hide();
				SyntacticSugar.CurrentDispatcherInvoke(() =>
				{
					MessageWindow messageWindow = new MessageWindow(message);
					messageWindow.Owner = ViewHelper.MainWindow;
					messageWindow.ShowDialog();
				});
			});
		}

		private static void Cancel()
		{
			IsCancelShare = true;
			PptAnalyzer.IsBreakExport = true;
			CancellationTokenSource?.Cancel();
		}
	}
}
