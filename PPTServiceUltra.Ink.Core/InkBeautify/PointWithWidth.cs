using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 readonly record struct PointWithWidth → net4.5 struct + 运算符
	public struct PointWithWidth
	{
		public Point Point { get; private set; }

		public double Width { get; private set; }

		public PointWithWidth(Point point, double width)
		{
			Point = point;
			Width = width;
		}

		public PointWithWidth(double x, double y, double width)
			: this(new Point(x, y), width)
		{
		}

		public PointWithWidth(BasicPoint point)
			: this(point.X, point.Y, point.Width)
		{
		}

		public double X { get { return Point.X; } }

		public double Y { get { return Point.Y; } }

		public static PointWithWidth operator +(PointWithWidth left, PointWithWidth right)
		{
			return new PointWithWidth(left.X + right.X, left.Y + right.Y, left.Width + right.Width);
		}

		public static PointWithWidth operator *(PointWithWidth left, double right)
		{
			return new PointWithWidth(left.X * right, left.Y * right, left.Width * right);
		}
	}
}
