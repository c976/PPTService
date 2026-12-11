using PPTServiceUltra.Ink.Core.Storage;
using PPTServiceUltra.Ink.Core.Storage.Standard;

namespace PPTServiceUltra.Paint.Inks.Storage
{
	// 1:1 移植自 net6 的 BeautifiedInkSaveInfo（命名空间按 PPT 项目调整）
	[SaveInfoContract("BeautifiedInk", Description = "美化笔")]
	public class BeautifiedInkSaveInfo : InkSaveInfo
	{
		[SaveInfoMember("HasStartPoint", Description = "该笔迹的第一个点是否是书写的第一个点。")]
		public bool HasStartPoint { get; set; }

		[SaveInfoMember("HasEndPoint", Description = "该笔迹的最后一个点是否是书写的最后一个点。")]
		public bool HasEndPoint { get; set; }
	}
}
