using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace PPTServiceUltra.Ink.Core.InkBeautify
{

public static class PolygonGenerator
{
	public struct normal_line
	{
		public double a;

		public double b;

		public double c;
	}

	// net4.5/C#6 不支持 struct 字段初始化表达式和显式无参构造 → 改为 class，语义等价
	public class connect_info
	{
		public int big_idx = -1;

		public int small_idx = -1;

		public PolyPoint add_point = new PolyPoint();
	}

	public class cross_region
	{
		public point_poly_relation relation = point_poly_relation.relation_unknow;

		public PolyPoint on_big_point = default(PolyPoint);

		public int on_big_p_idx = 0;

		public PolyPoint small_point = default(PolyPoint);

		public int small_p_idx = 0;

		public MergeDirection small_p_direction = (MergeDirection)0;
	}

	public enum point_poly_relation
	{
		out_poly = 1,
		on_poly,
		in_poly,
		relation_unknow
	}

	public struct my_vector
	{
		public double X;

		public double Y;
	}

	public class line_info
	{
		public double k;

		public double b;

		public double ref_x;

		public bool k_unavailable;
	}

	public struct PolyPoint
	{
		public PolyPoint(Point point, int index = 0, MergeDirection direction = MergeDirection.MergeUnknow)
		{
			Point = point;
			Index = index;
			Direction = direction;
		}

		public Point Point { get; set; }

		public double X => Point.X;

		public double Y => Point.Y;

		public int Index { get; set; }

		public MergeDirection Direction { get; set; }
	}

	public class MergePoly
	{
		public List<PolyPoint> UpPoly = new List<PolyPoint>();

		public List<PolyPoint> DownPoly = new List<PolyPoint>();

		public List<Point> WholePoly = new List<Point>();
	}

	private static readonly Point[] PenCapPoints = new Point[] {new Point(-0.7973063625574074, -0.6026110738428195), new Point(-0.7329583569843644, -0.6314567315134939), new Point(-0.6686103514113215, -0.6514268022085762), new Point(-0.5842922751431961, -0.6647401826719644), new Point(-0.5132875793384591, -0.6691779761597605), new Point(-0.4489395737654161, -0.6669590794158624), new Point(-0.3890293616801692, -0.6558645956963723), new Point(-0.32690025285102425, -0.640332318489086), new Point(-0.14051292636358942, -0.5804221064038392), new Point(0.05918778058723364, -0.507198513855204), new Point(0.37427111822075443, -0.3873780896847102), new Point(0.5895041023788637, -0.2964033231848908), new Point(0.7625780484029103, -0.21652304040456158), new Point(0.8335827442076474, -0.18102069250219305), new Point(0.9090252335001806, -0.12111048041694614), new Point(0.9600598586098353, -0.041230197636616915), new Point(0.9911244130244079, 0.05196346560710051), new Point(1.0, 0.13184374838742974), new Point(0.9889055162805098, 0.22725630837504518), new Point(0.9667165488415295, 0.3093554878992724), new Point(0.9068063367562825, 0.44248929253315444), new Point(0.8513339181588317, 0.5112750915939935), new Point(0.806955983280871, 0.5556530264719542), new Point(0.6871355591103773, 0.6510655864595697), new Point(0.5828474121471696, 0.7087569018009185), new Point(0.48521595541565615, 0.7486970431910831), new Point(0.343206563806182, 0.7886371845812478), new Point(0.2411373135868724, 0.8063883585324321), new Point(0.12797357964807268, 0.7997316683007379), new Point(0.043655503379947405, 0.7753238041178595), new Point(-0.022911398936993614, 0.739821456215491), new Point(-0.14051292636358942, 0.6599411734351618), new Point(-0.3468703235461066, 0.477991640435523), new Point(-0.5598844109603178, 0.23391299860673928), new Point(-0.6486402807162391, 0.12962485164353169), new Point(-0.7418339439599566, 0.016461117704731968), new Point(-0.8039630527891015, -0.05898137158780119), new Point(-0.9149078899840032, -0.21652304040456158), new Point(-0.9415346509107796, -0.2697765622581144), new Point(-0.9570669281180658, -0.3296867743433613), new Point(-0.96372361834976, -0.3940347799164043), new Point(-0.9570669281180658, -0.45616388874554925), new Point(-0.9104700964962071, -0.5271685845502864)};

	private static readonly Point[] SimplePoints = PenCapPoints;

	public static List<Point> get_stroke_polygon(List<PointWithWidth> inter_points, ref MergePoly bigPolygon, out bool newBigPolygon)
	{
		List<List<PolyPoint>> list = new List<List<PolyPoint>>();
		List<PolyPoint> list2 = get_cap_points(inter_points, list);
		merge_cap_points(list2, list);
		MergePoly mergePoly = get_poly(inter_points.Select((PointWithWidth x) => x.Point).ToList(), list2);
		if (bigPolygon.UpPoly.Count == 0)
		{
			bigPolygon = mergePoly;
			bigPolygon.WholePoly = list2.Select((PolyPoint x) => x.Point).ToList();
			newBigPolygon = true;
		}
		else if (merge_poly(ref bigPolygon, mergePoly))
		{
			List<PolyPoint> upPoly = bigPolygon.UpPoly;
			List<PolyPoint> downPoly = bigPolygon.DownPoly;
			List<PolyPoint> list3 = new List<PolyPoint>();
			list3.AddRange(downPoly);
			list3.AddRange(upPoly);
			bigPolygon.WholePoly = list3.Select((PolyPoint x) => x.Point).ToList();
			newBigPolygon = false;
		}
		else
		{
			bigPolygon = mergePoly;
			bigPolygon.WholePoly = list2.Select((PolyPoint x) => x.Point).ToList();
			newBigPolygon = true;
		}
		return list2.Select((PolyPoint x) => x.Point).ToList();
	}

	private static List<PolyPoint> get_cap_points(List<PointWithWidth> interPoints, List<List<PolyPoint>> allCap)
	{
		List<PolyPoint> list = new List<PolyPoint>();
		for (int i = 0; i < interPoints.Count; i++)
		{
			PointWithWidth pointWithWidth = interPoints[i];
			List<PolyPoint> list2 = new List<PolyPoint>();
			foreach (Point item2 in (i == 0) ? PenCapPoints : SimplePoints)
			{
				PolyPoint item = new PolyPoint
				{
					Point = new Point
					{
						X = pointWithWidth.Width / 2.0 * item2.X + pointWithWidth.X,
						Y = pointWithWidth.Width / 2.0 * item2.Y + pointWithWidth.Y
					},
					Index = i
				};
				list.Add(item);
				list2.Add(item);
			}
			allCap.Add(list2);
		}
		return list;
	}

	private static void sort_points_tan(List<PolyPoint> capPoints)
	{
		PolyPoint leftPoint = capPoints[0];
		PolyPoint[] array = capPoints.Skip(1).ToArray();
		Array.Sort(array.Select((PolyPoint capPoint) => (capPoint.Y - leftPoint.Y) / (capPoint.X - leftPoint.X + 1E-05)).ToArray(), array);
		capPoints.Clear();
		capPoints.Add(leftPoint);
		capPoints.AddRange(array);
	}

	private static bool check_ccw(PolyPoint p1, PolyPoint p2, PolyPoint p3)
	{
		return (p3.Y - p1.Y) * (p2.X - p1.X) > (p2.Y - p1.Y) * (p3.X - p1.X);
	}

	private static void cap_point_filter(List<PolyPoint> capPoints)
	{
		List<PolyPoint> list = new List<PolyPoint>(80)
		{
			capPoints[0],
			capPoints[1]
		};
		int num = 0;
		int num2 = 2;
		while (num2 < capPoints.Count)
		{
			PolyPoint p = list[num];
			PolyPoint p2 = list[num + 1];
			PolyPoint polyPoint = capPoints[num2];
			if (check_ccw(p, p2, polyPoint))
			{
				list.Add(polyPoint);
				num++;
				num2++;
				continue;
			}
			list.RemoveAt(list.Count - 1);
			if (num == 0)
			{
				list.Add(polyPoint);
				num2++;
			}
			else
			{
				num--;
			}
		}
		capPoints.Clear();
		capPoints.AddRange(list);
	}

	public static void merge_cap_points(List<PolyPoint> capPoints, List<List<PolyPoint>> allCaps)
	{
		capPoints.Sort((PolyPoint left, PolyPoint right) => left.X.CompareTo(right.X));
		sort_points_tan(capPoints);
		cap_point_filter(capPoints);
		fix_poly_line(capPoints, allCaps);
	}

	private static void fix_poly_line(List<PolyPoint> capPoints, List<List<PolyPoint>> allCaps)
	{
		int num = -1;
		int index = -1;
		int num2 = -1;
		int num3 = -1;
		int num4 = -1;
		for (int i = 0; i < capPoints.Count; i++)
		{
			int num5 = i;
			int num6 = (i + 1) % capPoints.Count;
			PolyPoint polyPoint = capPoints[num5];
			PolyPoint polyPoint2 = capPoints[num6];
			int num7 = Math.Abs(polyPoint2.Index - polyPoint.Index);
			if (num7 > num2)
			{
				num2 = num7;
				num = num5;
				index = num6;
				num3 = polyPoint.Index;
				num4 = polyPoint2.Index;
			}
		}
		if (num2 <= 1)
		{
			return;
		}
		normal_line tmpLine = get_normal_line(capPoints[num].Point, capPoints[index].Point);
		bool flag = num3 > num4;
		List<PolyPoint> list = new List<PolyPoint>();
		for (int j = 1; j < num2; j++)
		{
			int index2 = (flag ? (num3 - j) : (num3 + j));
			PolyPoint resPoint = new PolyPoint();
			if (get_nearest_point(allCaps[index2], tmpLine, ref resPoint))
			{
				list.Add(resPoint);
			}
		}
		if (list.Count > 0)
		{
			capPoints.InsertRange(num + 1, list);
		}
	}

	private static normal_line get_normal_line(Point p1, Point p2)
	{
		return new normal_line
		{
			a = p2.Y - p1.Y,
			b = p1.X - p2.X,
			c = p2.X * p1.Y - p1.X * p2.Y
		};
	}

	private static bool get_nearest_point(List<PolyPoint> capPoints, normal_line tmpLine, ref PolyPoint resPoint)
	{
		PolyPoint polyPoint = new PolyPoint();
		double num = 100000000.0;
		bool flag = false;
		foreach (PolyPoint capPoint in capPoints)
		{
			double dist = -1.0;
			if (point_line_dist(capPoint.X, capPoint.Y, tmpLine, ref dist) && dist < num)
			{
				polyPoint = capPoint;
				num = dist;
				flag = true;
			}
		}
		if (flag)
		{
			resPoint = polyPoint;
		}
		return flag;
	}

	private static double point_line_dist(double x, double y, line_info lineParam)
	{
		if (!lineParam.k_unavailable)
		{
			return Math.Abs(lineParam.k * x - y + lineParam.b) / Math.Sqrt(1.0 + lineParam.k * lineParam.k);
		}
		return Math.Abs(x - lineParam.ref_x);
	}

	private static bool point_line_dist(double x, double y, normal_line line, ref double dist)
	{
		double num = Math.Abs(line.a * x + line.b * y + line.c);
		double num2 = Math.Sqrt(line.a * line.a + line.b * line.b);
		if (num2 != 0.0)
		{
			dist = num / num2;
			return true;
		}
		return false;
	}

	private static MergePoly get_poly(List<Point> inter_points, List<PolyPoint> cap_points)
	{
		line_info verticalLine = new line_info();
		line_info verticalLine2 = new line_info();
		Point point = inter_points[0];
		Point point2 = inter_points[inter_points.Count - 1];
		get_vertical_line(point, point2, ref verticalLine, refFirstNode: true);
		get_vertical_line(point, point2, ref verticalLine2, refFirstNode: false);
		return split_cap_points(cap_points, point, point2, verticalLine, verticalLine2);
	}

	private static void get_vertical_line(Point startInterPoint, Point endInterPoint, ref line_info verticalLine, bool refFirstNode)
	{
		double num = -1.0;
		double num2 = -1.0;
		double b = -1.0;
		double ref_x = -1.0;
		bool k_unavailable = false;
		double y = startInterPoint.Y;
		double x = startInterPoint.X;
		double y2 = endInterPoint.Y;
		double x2 = endInterPoint.X;
		double num3 = x2 - x;
		double num4 = y2 - y;
		if (num3 != 0.0)
		{
			num = num4 / num3;
			if (num != 0.0)
			{
				num2 = -1.0 / num;
				b = ((!refFirstNode) ? (y2 - x2 * num2) : (y - x * num2));
			}
			else
			{
				k_unavailable = true;
				ref_x = (refFirstNode ? x : x2);
			}
		}
		else
		{
			num2 = 0.0;
			b = (refFirstNode ? y : y2);
		}
		verticalLine.b = b;
		verticalLine.k = num2;
		verticalLine.ref_x = ref_x;
		verticalLine.k_unavailable = k_unavailable;
	}

	private static MergePoly split_cap_points(List<PolyPoint> cap_points, Point start_inter_point, Point end_inter_point, line_info start_vertical, line_info end_vertical)
	{
		bool flag = point_line_side(end_inter_point.X, end_inter_point.Y, start_vertical);
		bool flag2 = point_line_side(start_inter_point.X, start_inter_point.Y, end_vertical);
		flag = !flag;
		flag2 = !flag2;
		int num = -1;
		int num2 = -1;
		double num3 = -1.0;
		double num4 = -1.0;
		bool flag3 = false;
		double num5 = 0.0;
		for (int i = 0; i < cap_points.Count; i++)
		{
			PolyPoint polyPoint = cap_points[i];
			double x = polyPoint.X;
			double y = polyPoint.Y;
			flag3 = point_line_side(x, y, start_vertical);
			bool flag4 = point_line_side(x, y, end_vertical);
			if (flag3 == flag)
			{
				num5 = point_line_dist(x, y, start_vertical);
				if (num5 > num3)
				{
					num3 = num5;
					num = i;
				}
			}
			if (flag4 == flag2)
			{
				num5 = point_line_dist(x, y, end_vertical);
				if (num5 > num4)
				{
					num4 = num5;
					num2 = i;
				}
			}
		}
		bool flag5 = false;
		MergePoly mergePoly = new MergePoly();
		int num6 = num;
		while (true)
		{
			int num7 = num6 % cap_points.Count;
			if (num7 == num && num6 > num)
			{
				break;
			}
			if (num7 == num2)
			{
				flag5 = true;
			}
			if (flag5)
			{
				cap_points[num7] = new PolyPoint(cap_points[num7].Point, cap_points[num7].Index, MergeDirection.MergeUp);
				mergePoly.UpPoly.Add(cap_points[num7]);
			}
			else
			{
				cap_points[num7] = new PolyPoint(cap_points[num7].Point, cap_points[num7].Index, MergeDirection.MergeDown);
				mergePoly.DownPoly.Add(cap_points[num7]);
			}
			num6++;
		}
		return mergePoly;
	}

	private static bool point_line_side(double x, double y, line_info lineParam)
	{
		if (!lineParam.k_unavailable)
		{
			return y > x * lineParam.k + lineParam.b;
		}
		return x > lineParam.ref_x;
	}

	private static bool merge_poly(ref MergePoly big_poly, MergePoly small_poly)
	{
		double max_x = 0.0;
		double min_x = 0.0;
		double max_y = 0.0;
		double min_y = 0.0;
		int up_size = 0;
		int down_size = 0;
		List<PolyPoint> sub_poly = get_sub_poly(big_poly, ref up_size, ref down_size, ref max_x, ref max_y, ref min_x, ref min_y);
		List<connect_info> up_connect_info = new List<connect_info>();
		List<connect_info> down_connect_info = new List<connect_info>();
		get_cross_point(sub_poly, small_poly, max_x, max_y, min_x, min_y, ref up_connect_info, ref down_connect_info);
		return connect_poly(ref big_poly, small_poly, ref up_size, down_size, up_connect_info, down_connect_info);
	}

	private static void get_cross_point(List<PolyPoint> sub_poly, MergePoly small_poly, double max_x, double max_y, double min_x, double min_y, ref List<connect_info> up_connect_info, ref List<connect_info> down_connect_info)
	{
		List<PolyPoint> upPoly = small_poly.UpPoly;
		List<PolyPoint> downPoly = small_poly.DownPoly;
		up_connect_info = get_one_side_cross_point(sub_poly, upPoly, MergeDirection.MergeUp, max_x, max_y, min_x, min_y);
		down_connect_info = get_one_side_cross_point(sub_poly, downPoly, MergeDirection.MergeDown, max_x, max_y, min_x, min_y);
	}

	private static List<connect_info> get_one_side_cross_point(List<PolyPoint> sub_poly, List<PolyPoint> small_poly, MergeDirection side_direction, double max_x, double max_y, double min_x, double min_y)
	{
		int num = 0;
		int num2 = 0;
		List<connect_info> list = new List<connect_info>();
		PolyPoint small_p;
		if (side_direction == MergeDirection.MergeUp)
		{
			small_p = small_poly[small_poly.Count - 1];
			num = small_poly.Count - 2;
			num2 = small_poly.Count - 1;
		}
		else
		{
			small_p = small_poly[0];
			num = 1;
			num2 = 0;
		}
		cross_region cross_region2 = check_point_poly_relation(small_p, sub_poly, max_x, max_y, min_x, min_y);
		point_poly_relation relation = cross_region2.relation;
		cross_region2.small_p_idx = num2;
		if (relation != point_poly_relation.in_poly)
		{
			return list;
		}
		int num3 = num;
		connect_info item = default(connect_info);
		while (true)
		{
			PolyPoint polyPoint;
			PolyPoint last_small_point;
			if (side_direction == MergeDirection.MergeUp)
			{
				polyPoint = small_poly[num3];
				last_small_point = small_poly[num3 + 1];
			}
			else
			{
				polyPoint = small_poly[num3];
				last_small_point = small_poly[num3 - 1];
			}
			cross_region cross_region3 = check_point_poly_relation(polyPoint, sub_poly, max_x, max_y, min_x, min_y);
			cross_region3.small_p_idx = num3;
			if (cross_region3.relation == point_poly_relation.out_poly && relation != point_poly_relation.out_poly)
			{
				if (relation == point_poly_relation.on_poly && cross_region2.on_big_point.Direction == cross_region2.small_point.Direction)
				{
					if (cross_region2.small_p_direction == MergeDirection.MergeUp)
					{
						item.big_idx = cross_region2.on_big_p_idx + 1;
						item.small_idx = cross_region2.small_p_idx - 1;
						item.add_point = cross_region2.on_big_point;
						list.Add(item);
					}
					if (cross_region2.small_p_direction == MergeDirection.MergeDown)
					{
						item.big_idx = cross_region2.on_big_p_idx - 1;
						item.small_idx = cross_region2.small_p_idx + 1;
						item.add_point = cross_region2.on_big_point;
						list.Add(item);
					}
				}
				else
				{
					connect_info item2 = new connect_info();
					int cross_sub_idx = -1;
					int cross_sub_idx2 = -1;
					PolyPoint res_cross_point = new PolyPoint();
					if (search_cross_point(sub_poly, polyPoint, last_small_point, ref cross_sub_idx, ref cross_sub_idx2, ref res_cross_point))
					{
						if (polyPoint.Direction == MergeDirection.MergeUp)
						{
							item2.big_idx = cross_sub_idx2;
							item2.small_idx = num3;
							item2.add_point = res_cross_point;
							list.Add(item2);
						}
						if (polyPoint.Direction == MergeDirection.MergeDown)
						{
							item2.big_idx = cross_sub_idx;
							item2.small_idx = num3;
							item2.add_point = res_cross_point;
							list.Add(item2);
						}
					}
				}
			}
			if (side_direction == MergeDirection.MergeUp)
			{
				num3--;
				if (num3 < 0)
				{
					break;
				}
			}
			else
			{
				num3++;
				if (num3 >= small_poly.Count)
				{
					break;
				}
			}
			relation = cross_region3.relation;
			cross_region2 = cross_region3;
		}
		if (list.Count != 1)
		{
			list.Clear();
		}
		return list;
	}

	private static cross_region check_point_poly_relation(PolyPoint small_p, List<PolyPoint> poly, double max_x, double max_y, double min_x, double min_y)
	{
		double x = small_p.X;
		double y = small_p.Y;
		cross_region result = new cross_region();
		result.relation = point_poly_relation.relation_unknow;
		result.small_point = small_p;
		result.small_p_direction = small_p.Direction;
		bool num = x > max_x || x < min_x;
		bool flag = y > max_y || y < min_y;
		if (num | flag)
		{
			result.relation = point_poly_relation.out_poly;
			return result;
		}
		List<double> list = new List<double>();
		for (int i = 0; i < poly.Count; i++)
		{
			PolyPoint on_big_point = poly[i];
			int num2 = (i + 1) % poly.Count;
			PolyPoint on_big_point2 = poly[num2];
			if (on_big_point.X == x && on_big_point.Y == y)
			{
				result.relation = point_poly_relation.on_poly;
				result.on_big_point = on_big_point;
				result.on_big_p_idx = i;
				return result;
			}
			if (on_big_point2.X == x && on_big_point2.Y == y)
			{
				result.relation = point_poly_relation.on_poly;
				result.on_big_point = on_big_point2;
				result.on_big_p_idx = num2;
				return result;
			}
			if ((!(y >= on_big_point.Y) || !(y <= on_big_point2.Y)) && (!(y <= on_big_point.Y) || !(y >= on_big_point2.Y)))
			{
				continue;
			}
			line_info res_line = new line_info();
			line_fitting(on_big_point.X, on_big_point.Y, on_big_point2.X, on_big_point2.Y, ref res_line);
			double num3 = 0.0;
			if (res_line.k != 0.0)
			{
				num3 = line_x(y, res_line);
			}
			else
			{
				if (y != on_big_point.Y || ((!(x >= on_big_point.X) || !(x <= on_big_point2.X)) && (!(x >= on_big_point2.X) || !(x <= on_big_point.X))))
				{
					continue;
				}
				num3 = x;
			}
			list.Add(num3);
		}
		int num4 = 0;
		int num5 = 0;
		int num6 = 0;
		for (int j = 0; j < list.Count; j++)
		{
			double num7 = list[j] - x;
			if (num7 > 0.0)
			{
				num4++;
			}
			else if (num7 == 0.0)
			{
				num6++;
			}
			else
			{
				num5++;
			}
		}
		if (num4 > 0 && num5 > 0)
		{
			result.relation = point_poly_relation.in_poly;
		}
		else if (num4 > 0 && num6 > 0)
		{
			result.relation = point_poly_relation.in_poly;
		}
		else if (num5 > 0 && num6 > 0)
		{
			result.relation = point_poly_relation.in_poly;
		}
		else
		{
			result.relation = point_poly_relation.out_poly;
		}
		return result;
	}

	private static void line_fitting(double x1, double y1, double x2, double y2, ref line_info res_line)
	{
		double num = -1.0;
		double b = -1.0;
		double ref_x = -1.0;
		bool k_unavailable = false;
		double num2 = x2 - x1;
		double num3 = y2 - y1;
		if (num2 != 0.0)
		{
			num = num3 / num2;
			b = y1 - x1 * num;
		}
		else
		{
			k_unavailable = true;
			ref_x = x1;
		}
		res_line = new line_info();
		res_line.b = b;
		res_line.k = num;
		res_line.ref_x = ref_x;
		res_line.k_unavailable = k_unavailable;
	}

	private static double line_x(double y, line_info line)
	{
		double num = 0.0;
		if (line.k_unavailable)
		{
			return line.ref_x;
		}
		return (y - line.b) / line.k;
	}

	private static bool search_cross_point(List<PolyPoint> sub_poly, PolyPoint now_small_point, PolyPoint last_small_point, ref int cross_sub_idx1, ref int cross_sub_idx2, ref PolyPoint res_cross_point)
	{
		List<PolyPoint> list = new List<PolyPoint>();
		for (int i = 0; i < sub_poly.Count; i++)
		{
			int num = (i + 1) % sub_poly.Count;
			PolyPoint polyPoint = sub_poly[i];
			PolyPoint polyPoint2 = sub_poly[num];
			bool flag = check_segment_cross(polyPoint, polyPoint2, now_small_point, last_small_point);
			bool flag2 = polyPoint.Direction == polyPoint2.Direction;
			bool flag3 = polyPoint.Direction == now_small_point.Direction;
			bool flag4 = polyPoint.Direction == last_small_point.Direction;
			if (flag & flag2 & flag3 & flag4)
			{
				double cross_x = 0.0;
				double cross_y = 0.0;
				if (line_cross(polyPoint, polyPoint2, now_small_point, last_small_point, ref cross_x, ref cross_y))
				{
					PolyPoint item = new PolyPoint
					{
						Point = new Point(cross_x, cross_y)
					};
					list.Add(item);
					cross_sub_idx1 = i;
					cross_sub_idx2 = num;
				}
			}
		}
		if (list.Count == 1)
		{
			res_cross_point = list[0];
			return true;
		}
		return false;
	}

	private static bool check_segment_cross(PolyPoint a, PolyPoint b, PolyPoint c, PolyPoint d)
	{
		my_vector a2 = default(my_vector);
		a2.X = c.X - a.X;
		a2.Y = c.Y - a.Y;
		my_vector b2 = default(my_vector);
		b2.X = d.X - a.X;
		b2.Y = d.Y - a.Y;
		my_vector a3 = default(my_vector);
		a3.X = c.X - b.X;
		a3.Y = c.Y - b.Y;
		my_vector b3 = default(my_vector);
		b3.X = d.X - b.X;
		b3.Y = d.Y - b.Y;
		my_vector a4 = default(my_vector);
		a4.X = a.X - c.X;
		a4.Y = a.Y - c.Y;
		my_vector b4 = default(my_vector);
		b4.X = b.X - c.X;
		b4.Y = b.Y - c.Y;
		my_vector a5 = default(my_vector);
		a5.X = a.X - d.X;
		a5.Y = a.Y - d.Y;
		my_vector b5 = default(my_vector);
		b5.X = b.X - d.X;
		b5.Y = b.Y - d.Y;
		double num = 1E-09;
		double num2 = vector_product(a2, b2);
		double num3 = vector_product(a3, b3);
		bool flag = num2 * num3 <= num;
		bool flag2 = num2 != 0.0 || num3 != 0.0;
		double num4 = vector_product(a4, b4);
		double num5 = vector_product(a5, b5);
		bool flag3 = num4 * num5 <= num;
		bool flag4 = num4 != 0.0 || num5 != 0.0;
		return flag & flag3 & flag4 & flag2;
	}

	public static double vector_product(my_vector a, my_vector b)
	{
		return a.X * b.Y - b.X * a.Y;
	}

	private static bool line_cross(PolyPoint p11, PolyPoint p12, PolyPoint p21, PolyPoint p22, ref double cross_x, ref double cross_y)
	{
		normal_line normal_line2 = get_normal_line(p11.Point, p12.Point);
		normal_line normal_line3 = get_normal_line(p21.Point, p22.Point);
		double num = normal_line2.a * normal_line3.b - normal_line3.a * normal_line2.b;
		if (num == 0.0)
		{
			cross_x = 0.0;
			cross_y = 0.0;
			return false;
		}
		double num2 = normal_line2.b * normal_line3.c - normal_line3.b * normal_line2.c;
		double num3 = normal_line3.a * normal_line2.c - normal_line2.a * normal_line3.c;
		cross_x = num2 / num;
		cross_y = num3 / num;
		return true;
	}

	private static bool connect_poly(ref MergePoly big_poly, MergePoly small_poly, ref int up_sub_size, int down_sub_size, List<connect_info> up_connect_info, List<connect_info> down_connect_info)
	{
		bool result = false;
		if (up_connect_info.Count != 1 || down_connect_info.Count != 1)
		{
			return result;
		}
		int big_idx = up_connect_info[0].big_idx;
		int small_idx = up_connect_info[0].small_idx;
		PolyPoint add_point = up_connect_info[0].add_point;
		int num = big_idx - down_sub_size;
		int num2 = small_idx;
		List<PolyPoint> upPoly = big_poly.UpPoly;
		List<PolyPoint> upPoly2 = small_poly.UpPoly;
		if (num < 0 || num >= upPoly.Count - 1 || num2 <= 0 || num2 >= upPoly2.Count - 1)
		{
			return false;
		}
		List<PolyPoint> list = new List<PolyPoint>();
		list.InsertRange(0, upPoly2.Take(num2));
		list.Add(add_point);
		list.AddRange(upPoly.Skip(num));
		int big_idx2 = down_connect_info[0].big_idx;
		int small_idx2 = down_connect_info[0].small_idx;
		PolyPoint add_point2 = down_connect_info[0].add_point;
		int num3 = big_idx2;
		int num4 = small_idx2;
		List<PolyPoint> downPoly = big_poly.DownPoly;
		List<PolyPoint> downPoly2 = small_poly.DownPoly;
		if (num3 <= 0 || num3 >= downPoly.Count - 1 || num4 < 0 || num4 >= downPoly2.Count - 1)
		{
			return false;
		}
		List<PolyPoint> list2 = new List<PolyPoint>();
		list2.InsertRange(0, downPoly.Take(downPoly.Count - down_sub_size + num3));
		list2.Add(add_point2);
		list2.AddRange(downPoly2.Skip(num4));
		big_poly.UpPoly = list;
		big_poly.DownPoly = list2;
		return true;
	}

	private static List<PolyPoint> get_sub_poly(MergePoly big_poly, ref int up_size, ref int down_size, ref double max_x, ref double max_y, ref double min_x, ref double min_y)
	{
		List<PolyPoint> upPoly = big_poly.UpPoly;
		List<PolyPoint> downPoly = big_poly.DownPoly;
		up_size = ((25 > upPoly.Count) ? upPoly.Count : 25);
		down_size = ((25 > downPoly.Count) ? downPoly.Count : 25);
		List<PolyPoint> list = new List<PolyPoint>();
		list.AddRange(upPoly.Take(up_size - 1));
		List<PolyPoint> list2 = new List<PolyPoint>();
		list2.AddRange(downPoly.Skip(downPoly.Count - (down_size - 1)));
		for (int i = 0; i < list.Count; i++)
		{
			PolyPoint polyPoint = list[i];
			list[i] = new PolyPoint(polyPoint.Point, polyPoint.Index, MergeDirection.MergeUp);
			polyPoint = list[i];
			if (i == 0)
			{
				max_x = polyPoint.X;
				min_x = polyPoint.X;
				max_y = polyPoint.Y;
				min_y = polyPoint.Y;
				continue;
			}
			if (polyPoint.X > max_x)
			{
				max_x = polyPoint.X;
			}
			if (polyPoint.X < min_x)
			{
				min_x = polyPoint.X;
			}
			if (polyPoint.Y > max_y)
			{
				max_y = polyPoint.Y;
			}
			if (polyPoint.Y < min_y)
			{
				min_y = polyPoint.Y;
			}
		}
		for (int j = 0; j < list2.Count; j++)
		{
			PolyPoint polyPoint3 = list2[j];
			list2[j] = new PolyPoint(polyPoint3.Point, polyPoint3.Index, MergeDirection.MergeDown);
			polyPoint3 = list2[j];
			if (polyPoint3.X > max_x)
			{
				max_x = polyPoint3.X;
			}
			if (polyPoint3.X < min_x)
			{
				min_x = polyPoint3.X;
			}
			if (polyPoint3.Y > max_y)
			{
				max_y = polyPoint3.Y;
			}
			if (polyPoint3.Y < min_y)
			{
				min_y = polyPoint3.Y;
			}
		}
		List<PolyPoint> list3 = new List<PolyPoint>();
		list3.AddRange(list2);
		list3.AddRange(list);
		return list3;
	}
}
}
