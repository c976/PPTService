using System.Text.RegularExpressions;

namespace PPTServiceUltra
{
	public static class RegexHelper
	{
		public static bool IsLocalPath(string path)
		{
			// path 为 null 时 Regex.Match 会抛 ArgumentNullException（参数名 input）。
			// 演示文稿路径取自 Presentation.FullName，新建未保存的演示文稿为空串，
			// 而 InitPptAnalyzer 可能被传入 null —— 这里统一按「不是本地路径」处理。
			if (string.IsNullOrEmpty(path))
			{
				return false;
			}
			return new Regex("^(?<fpath>([a-zA-Z]:\\\\)([\\s\\.\\-\\w]+\\\\)*)(?<fname>[\\w]+.[\\w]+)").Match(path).Success;
		}
	}
}
