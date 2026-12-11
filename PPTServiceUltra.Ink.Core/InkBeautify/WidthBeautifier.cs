using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 WidthBeautifier。
	// net4.5 语法降级：ImmutableArray→double[]，with→重建对象，switch 表达式→switch 语句，
	// Array.Empty→new[0]，Dictionary.TryAdd/Remove(key,out)→ContainsKey/Add + TryGetValue/Remove，
	// init→private set + 构造函数。算法参数(Filter2/3/4、exp 系数)完全不变。
	public class WidthBeautifier
	{
		private class WidthBeautifierUnit
		{
			private readonly List<BasicPoint> _rawPoints = new List<BasicPoint>();

			private PolygonGenerator.MergePoly _bigPolygon = new PolygonGenerator.MergePoly();

			private PointWithWidth _lastWidthPoints;

			public BasicPoint this[int index]
			{
				get { return _rawPoints[index]; }
				set { _rawPoints[index] = value; }
			}

			public WidthBeautifierUnit(InkPoint firstPoint)
			{
				_rawPoints.Add(new BasicPoint(firstPoint));
			}

			public Tuple<OutPoint[], OutPoint[], bool> add_point(double penWidth, InkPoint inputPoint, out PointWithWidth? lastRawPoint)
			{
				List<BasicPoint> rawPoints = _rawPoints;
				BasicPoint basicPoint = rawPoints[rawPoints.Count - 1];
				lastRawPoint = null;
				double num = basicPoint.Point.Distance(inputPoint.Point);
				int num2 = inputPoint.Timestamp - basicPoint.Timestamp;
				if (num2 == 0)
				{
					if (basicPoint.DeltaT == 0)
					{
						return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
					}
					num2 = basicPoint.DeltaT;
				}
				double degreeAngleFrom = inputPoint.Point.GetDegreeAngleFrom(basicPoint.Point);
				bool flag = degreeAngleFrom > -155.0 && degreeAngleFrom < -35.0;
				bool flag2 = (inputPoint.Status == PointerStatus.PointerStatusUp) & flag;
				if (num < 2.0 || num2 < 9)
				{
					if (!flag2)
					{
						return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
					}
					num2 = basicPoint.DeltaT;
				}
				double num3 = num / (double)num2;
				double num4 = (flag2 ? num3 : get_smooth_speed(num3));
				double width = get_raw_width(num4, penWidth, flag2);
				_rawPoints.Add(new BasicPoint(inputPoint, width, num2, num4));
				List<BasicPoint> rawPoints2 = _rawPoints;
				lastRawPoint = new PointWithWidth(rawPoints2[rawPoints2.Count - 1]);
				int count = _rawPoints.Count;
				if (count <= 2)
				{
					if (count == 2)
					{
						BasicPoint basicPoint2 = _rawPoints[1];
						_rawPoints[0] = _rawPoints[0].With(basicPoint2.DeltaT, basicPoint2.SmoothSpeed, basicPoint2.Width);
						return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
					}
					return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
				}
				List<PointWithWidth> rawPoints3 = _rawPoints.Select((BasicPoint x) => new PointWithWidth(x)).ToList();
				List<PointWithWidth> list = BezierPointInterpolation.bezier_interpolation(flag2, rawPoints3, _lastWidthPoints);
				_lastWidthPoints = list[list.Count - 1];
				bool newBigPolygon;
				List<Point> polygon = PolygonGenerator.get_stroke_polygon(list, ref _bigPolygon, out newBigPolygon);
				return Tuple.Create(
					format_output(polygon, inputPoint.StrokeId),
					format_output(_bigPolygon.WholePoly, inputPoint.StrokeId),
					newBigPolygon);
			}

			private double get_smooth_speed(double newSpeed)
			{
				if (newSpeed < 0.0)
				{
					throw new ArgumentOutOfRangeException("newSpeed");
				}
				int count = _rawPoints.Count;
				if (count <= 2)
				{
					switch (count)
					{
					case 1:
						return Filter2[0] * _rawPoints[0].SmoothSpeed + Filter2[1] * newSpeed;
					case 2:
						return Filter3[0] * _rawPoints[0].SmoothSpeed + Filter3[1] * _rawPoints[1].SmoothSpeed + Filter3[2] * newSpeed;
					default:
						throw new ArgumentOutOfRangeException();
					}
				}
				double num = Filter4[0];
				List<BasicPoint> rawPoints = _rawPoints;
				double num2 = num * rawPoints[rawPoints.Count - 3].SmoothSpeed;
				double num3 = Filter4[1];
				List<BasicPoint> rawPoints2 = _rawPoints;
				double num4 = num2 + num3 * rawPoints2[rawPoints2.Count - 2].SmoothSpeed;
				double num5 = Filter4[2];
				List<BasicPoint> rawPoints3 = _rawPoints;
				return num4 + num5 * rawPoints3[rawPoints3.Count - 1].SmoothSpeed + Filter4[3] * newSpeed;
			}
		}

		private readonly Dictionary<int, WidthBeautifierUnit> _widthBeautifiers = new Dictionary<int, WidthBeautifierUnit>();

		private static double[] Filter2 { get; } = new double[] { 0.15, 0.85 };

		private static double[] Filter3 { get; } = new double[] { 0.05, 0.1, 0.85 };

		private static double[] Filter4 { get; } = new double[] { 0.05, 0.05, 0.1, 0.8 };

		public Tuple<OutPoint[], OutPoint[], bool> AddPoint(double thickness, InkPoint inputPoint, out PointWithWidth? pointWithWidth)
		{
			switch (inputPoint.Status)
			{
			case PointerStatus.PointerStatusDown:
			{
				WidthBeautifierUnit unit = new WidthBeautifierUnit(inputPoint);
				pointWithWidth = new PointWithWidth(unit[0]);
				if (!_widthBeautifiers.ContainsKey(inputPoint.StrokeId))
				{
					_widthBeautifiers.Add(inputPoint.StrokeId, unit);
				}
				return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
			}
			case PointerStatus.PointerStatusMove:
			{
				WidthBeautifierUnit value2;
				if (!_widthBeautifiers.TryGetValue(inputPoint.StrokeId, out value2))
				{
					pointWithWidth = null;
					return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
				}
				return value2.add_point(thickness, inputPoint, out pointWithWidth);
			}
			case PointerStatus.PointerStatusUp:
			{
				WidthBeautifierUnit value;
				if (!_widthBeautifiers.TryGetValue(inputPoint.StrokeId, out value))
				{
					pointWithWidth = null;
					return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
				}
				_widthBeautifiers.Remove(inputPoint.StrokeId);
				return value.add_point(thickness, inputPoint, out pointWithWidth);
			}
			default:
				pointWithWidth = null;
				return Tuple.Create(new OutPoint[0], new OutPoint[0], false);
			}
		}

		public void Clear()
		{
			_widthBeautifiers.Clear();
		}

		private static double get_raw_width(double newSmoothSpeed, double maxWidth, bool isTail)
		{
			if (newSmoothSpeed < 0.0)
			{
				throw new ArgumentOutOfRangeException("newSmoothSpeed");
			}
			if (!isTail)
			{
				return maxWidth * Math.Max(Math.Exp(-1.8 * newSmoothSpeed), 0.05);
			}
			return maxWidth * Math.Exp(-3.8 * newSmoothSpeed);
		}

		private static OutPoint[] format_output(List<Point> capPoints, int strokeId)
		{
			OutPoint[] array = new OutPoint[capPoints.Count];
			for (int i = 0; i < capPoints.Count; i++)
			{
				array[i] = new OutPoint(capPoints[i], 0f, strokeId);
			}
			return array;
		}
	}
}
