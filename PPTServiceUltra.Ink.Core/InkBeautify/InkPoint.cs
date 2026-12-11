using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 InkPoint（readonly struct + init 属性 → net4.5 用构造函数 + private set）
	public struct InkPoint
	{
		public Point Point { get; private set; }

		public int Timestamp { get; private set; }

		public float Pressure { get; private set; }

		public int StrokeId { get; private set; }

		public PointerStatus Status { get; private set; }

		public InkPoint(Point point, int timestamp, float pressure, int strokeId, PointerStatus status)
		{
			Point = point;
			Timestamp = timestamp;
			Pressure = pressure;
			StrokeId = strokeId;
			Status = status;
		}
	}
}
