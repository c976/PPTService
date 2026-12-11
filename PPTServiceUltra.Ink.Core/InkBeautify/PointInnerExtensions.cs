using System;
using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	public static class PointInnerExtensions
	{
		public static double Distance(this Point @this, Point other)
		{
			double num = @this.X - other.X;
			double num2 = @this.Y - other.Y;
			return Math.Sqrt(num * num + num2 * num2);
		}

		public static double GetDegreeAngleFrom(this Point @this, Point other)
		{
			return Math.Atan2(@this.Y - other.Y, @this.X - other.X) * (180.0 / Math.PI);
		}
	}
}
