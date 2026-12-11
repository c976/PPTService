using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 readonly record struct OutPoint → net4.5 struct + 构造函数
	public struct OutPoint
	{
		public Point Point { get; private set; }

		public float Width { get; private set; }

		public int InkId { get; private set; }

		public OutPoint(Point point, float width, int inkId)
		{
			Point = point;
			Width = width;
			InkId = inkId;
		}

		public double X { get { return Point.X; } }

		public double Y { get { return Point.Y; } }
	}
}
