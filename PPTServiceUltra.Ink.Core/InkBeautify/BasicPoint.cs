using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 record BasicPoint → net4.5 普通 class
	public class BasicPoint
	{
		public InkPoint InputPoint { get; private set; }

		public double Width { get; set; }

		public int DeltaT { get; set; }

		public double SmoothSpeed { get; set; }

		public BasicPoint(InkPoint inputPoint, double width = 0.0, int deltaT = 0, double smoothSpeed = 0.0)
		{
			InputPoint = inputPoint;
			Width = width;
			DeltaT = deltaT;
			SmoothSpeed = smoothSpeed;
		}

		public Point Point { get { return InputPoint.Point; } }

		public double X { get { return Point.X; } }

		public double Y { get { return Point.Y; } }

		public int Timestamp { get { return InputPoint.Timestamp; } }

		public double Pressure { get { return InputPoint.Pressure; } }

		public double HalfWidth { get { return Width / 2.0; } }

		// net6 里 with 表达式修改这三个属性，这里显式提供复制方法
		public BasicPoint With(int deltaT, double smoothSpeed, double width)
		{
			return new BasicPoint(InputPoint, width, deltaT, smoothSpeed);
		}
	}
}
