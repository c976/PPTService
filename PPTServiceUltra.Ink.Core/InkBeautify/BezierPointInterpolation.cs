using System;
using System.Collections.Generic;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{
	// 1:1 移植自 net6 的 BezierPointInterpolation。
	// net4.5 语法降级：ImmutableArray<T> → T[]，ImmutableArray.Create → new[]，
	// CreateBuilder/ToImmutable → List<T>/ToArray()。算法与参数表完全不变。
	public static class BezierPointInterpolation
	{
		private static readonly double[][][] BezierParams = get_bezier_params();

		private static readonly double[][][] BezierParamsTail = get_bezier_params_tail();

		public static List<PointWithWidth> bezier_interpolation(bool isTail, IList<PointWithWidth> rawPoints, PointWithWidth lastWidthPoint)
		{
			if (rawPoints.Count < 3)
			{
				throw new NotSupportedException("当前笔迹点数量超过 2 个点时才能计算贝塞尔曲线插值");
			}
			PointWithWidth pointWithWidth = ((rawPoints.Count == 3) ? rawPoints[0] : lastWidthPoint);
			PointWithWidth pointWithWidth2 = rawPoints[rawPoints.Count - 2];
			PointWithWidth pointWithWidth3 = rawPoints[rawPoints.Count - 1];
			double num = pointWithWidth2.Point.Distance(rawPoints[rawPoints.Count - 3].Point);
			int num2;
			if (num < 10.0)
			{
				num2 = 3;
			}
			else if (num < 20.0)
			{
				num2 = 4;
			}
			else if (num < 40.0)
			{
				num2 = 5;
			}
			else
			{
				num2 = ((!(num < 60.0)) ? 7 : 6);
			}
			int index = num2;
			List<PointWithWidth> list = new List<PointWithWidth>();
			foreach (double[] item2 in (isTail ? BezierParamsTail : BezierParams)[index])
			{
				double num3 = item2[0];
				double num4 = item2[1];
				double num5 = item2[2];
				PointWithWidth item = pointWithWidth * num3 + pointWithWidth2 * num4 + pointWithWidth3 * num5;
				list.Add(item);
			}
			return list;
		}

		private static double[][][] get_bezier_params()
		{
			List<double[][]> builder = new List<double[][]>();
			for (int i = 1; i <= 12; i++)
			{
				double num = 0.5 / (double)i;
				List<double[]> builder2 = new List<double[]>();
				for (int j = 0; j <= i + 1; j++)
				{
					double num2 = (double)j * num;
					double[] item = new double[] { Math.Pow(1.0 - num2, 2.0), 2.0 * num2 * (1.0 - num2), Math.Pow(num2, 2.0) };
					builder2.Add(item);
				}
				builder.Add(builder2.ToArray());
			}
			return builder.ToArray();
		}

		private static double[][][] get_bezier_params_tail()
		{
			List<double[][]> builder = new List<double[][]>();
			for (int i = 1; i <= 24; i++)
			{
				double num = 1.0 / (double)i;
				List<double[]> builder2 = new List<double[]>();
				for (int j = 0; j <= i; j++)
				{
					double num2 = (double)j * num;
					double[] item = new double[] { Math.Pow(1.0 - num2, 2.0), 2.0 * num2 * (1.0 - num2), Math.Pow(num2, 2.0) };
					builder2.Add(item);
				}
				builder.Add(builder2.ToArray());
			}
			return builder.ToArray();
		}
	}
}
