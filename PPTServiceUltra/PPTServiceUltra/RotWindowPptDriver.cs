using System;

namespace PPTServiceUltra
{
	/// <summary>
	/// ROT 窗口检测通道：不读取 COM / ROT，只枚举 PowerPoint / WPS 的放映窗口，
	/// 窗口出现即认为放映开始，消失即认为放映结束。翻页由基类用键盘消息实现。
	/// </summary>
	internal sealed class RotWindowPptDriver : WindowPptDriverBase
	{
		protected override IntPtr FindShowWindow()
		{
			return ProcessHelper.FindSlideShowWindow();
		}
	}
}
