using PPTServiceUltra.Ink.Core.InkBeautify;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PPTServiceUltra.Paint.Framework;
using PPTServiceUltra.Paint.Framework.Level;
using PPTServiceUltra.Paint.Inks.Storage;
using PPTServiceUltra.Ink.Core.Storage;

namespace PPTServiceUltra.Paint.Inks
{

internal class BeautifiedInk : Ink, IElementSaveInfo, ISavable<BeautifiedInkSaveInfo>, ISavable
{
	private class PathInk : Canvas
	{
		private readonly Canvas _canvas;

		private readonly GeometryGroup _tipGeometry;

		private readonly SolidColorBrush _brush;

		private int _tipCount;

		public PathInk(DrawingAttributes drawingAttributes)
		{
			_canvas = new Canvas
			{
				SnapsToDevicePixels = false,
				UseLayoutRounding = false
			};
			Canvas canvas = new Canvas
			{
				SnapsToDevicePixels = false,
				UseLayoutRounding = false
			};
			_tipGeometry = new GeometryGroup
			{
				FillRule = FillRule.Nonzero
			};
			Children.Add(_canvas);
			Children.Add(canvas);
			_brush = new SolidColorBrush(drawingAttributes.Color);
			_brush.Freeze();
			canvas.Children.Add(new Path
			{
				Data = _tipGeometry,
				Fill = _brush
			});
		}

		public void AddPath(PathGeometry path)
		{
			if (_tipCount >= 18)
			{
				PathGeometry outlinedPathGeometry = _tipGeometry.GetOutlinedPathGeometry();
				outlinedPathGeometry.Freeze();
				_canvas.Children.Add(new Path
				{
					Data = outlinedPathGeometry,
					Fill = _brush
				});
				_tipGeometry.Children.Clear();
				_tipCount = 0;
			}
			_tipGeometry.Children.Add(path);
			_tipCount++;
		}

		public void ReplacePath(PathGeometry path)
		{
			_tipGeometry.Children.RemoveAt(_tipGeometry.Children.Count - 1);
			_tipGeometry.Children.Add(path);
		}
	}

	private PathInk _pathInk;

	private bool HasStartPoint { get; set; }

	private bool HasEndPoint { get; set; }

	private bool IsWriting { get; set; }

	public IElementSaveInfoProvider ElementSaveInfoProvider { get; }

	public BeautifiedInk(Stroke stroke, bool isWriting = false)
		: base(stroke)
	{
		HasStartPoint = isWriting;
		IsWriting = isWriting;
		if (isWriting)
		{
			_pathInk = new PathInk(stroke.DrawingAttributes);
			Children.Add(_pathInk);
		}
		ElementSaveInfoProvider = this.GetElementSaveInfoProvider<BeautifiedInkSaveInfo>();
	}

	public BeautifiedInk()
	{
		ElementSaveInfoProvider = this.GetElementSaveInfoProvider<BeautifiedInkSaveInfo>();
	}

	protected override void OnRender(DrawingContext drawingContext)
	{
		DrawingAttributes drawingAttributes = InnerStroke.DrawingAttributes;
		double width = drawingAttributes.Width;
		SolidColorBrush solidColorBrush = new SolidColorBrush(drawingAttributes.Color);
		solidColorBrush.Freeze();
		if (IsWriting)
		{
			if (InnerStroke.StylusPoints.Count < 3)
			{
				Stroke innerStroke = InnerStroke;
				if (innerStroke.StylusPoints.Count == 1)
				{
					innerStroke = innerStroke.Clone();
					StylusPointCollection stylusPoints = innerStroke.StylusPoints;
					StylusPoint value = innerStroke.StylusPoints[0];
					value.PressureFactor = 0.5f;
					stylusPoints[0] = value;
				}
				RenderStroke(drawingContext, solidColorBrush, width, InnerStroke);
			}
			return;
		}
		if (((IErasableInk)this).IsErasing)
		{
			foreach (Stroke item in ((IErasableInk)this).TempInkContainer)
			{
				RenderStroke(drawingContext, solidColorBrush, width, item);
			}
			return;
		}
		RenderStroke(drawingContext, solidColorBrush, width, InnerStroke);
	}

	private void RenderStroke(DrawingContext drawingContext, SolidColorBrush solidColorBrush, double width, Stroke stroke)
	{
			StylusPointCollection stylusPoints2 = stroke.StylusPoints;
			PointWithWidth[] array = stylusPoints2.Select((StylusPoint x) => new PointWithWidth(x.X, x.Y, (double)x.PressureFactor * width)).ToArray();
			PolygonGenerator.MergePoly bigPolygon = new PolygonGenerator.MergePoly();
			if (stylusPoints2.Count < 3)
			{
				bool newBigPolygon;
				if (stylusPoints2.Count == 1)
				{
					PathGeometry pathGeometry = GetPathGeometry(PolygonGenerator.get_stroke_polygon(new List<PointWithWidth>(1) { array[0] }, ref bigPolygon, out newBigPolygon));
					pathGeometry.Freeze();
					drawingContext.DrawGeometry(solidColorBrush, null, pathGeometry);
				}
				else if (stylusPoints2.Count == 2)
				{
					PathGeometry pathGeometry2 = GetPathGeometry(PolygonGenerator.get_stroke_polygon(new List<PointWithWidth>(2)
					{
						array[0],
						array[1]
					}, ref bigPolygon, out newBigPolygon));
					pathGeometry2.Freeze();
					drawingContext.DrawGeometry(solidColorBrush, null, pathGeometry2);
				}
				return;
			}
			PointWithWidth pointWithWidth = array[0];
			int num;
			if (HasEndPoint)
			{
				StylusPoint stylusPoint = stylusPoints2[stylusPoints2.Count - 1];
				StylusPointCollection stylusPoints3 = InnerStroke.StylusPoints;
				num = ((stylusPoint == stylusPoints3[stylusPoints3.Count - 1]) ? 1 : 0);
			}
			else
			{
				num = 0;
			}
			bool flag = (byte)num != 0;
			List<PathGeometry> list = new List<PathGeometry>();
			bool newBigPolygon2;
			for (int num2 = 0; num2 < array.Length - 2; num2++)
			{
				List<PointWithWidth> list2 = BezierPointInterpolation.bezier_interpolation((num2 == array.Length - 3) & flag, new ArraySegment<PointWithWidth>(array, 0, num2 + 3), pointWithWidth);
				pointWithWidth = list2[list2.Count - 1];
				List<Point> strokePolygon = PolygonGenerator.get_stroke_polygon(list2, ref bigPolygon, out newBigPolygon2);
				if (!newBigPolygon2)
				{
					strokePolygon = bigPolygon.WholePoly;
					list.RemoveAt(list.Count - 1);
				}
				PathGeometry pathGeometry3 = GetPathGeometry(strokePolygon);
				pathGeometry3.Freeze();
				list.Add(pathGeometry3);
			}
			bool newBigPolygon3;
			if (!flag)
			{
				List<Point> strokePolygon2 = PolygonGenerator.get_stroke_polygon(new List<PointWithWidth>(2)
				{
					pointWithWidth,
					array[array.Length - 1]
				}, ref bigPolygon, out newBigPolygon3);
				if (!newBigPolygon3)
				{
					strokePolygon2 = bigPolygon.WholePoly;
					list.RemoveAt(list.Count - 1);
				}
				PathGeometry pathGeometry4 = GetPathGeometry(strokePolygon2);
				pathGeometry4.Freeze();
				list.Add(pathGeometry4);
			}
			foreach (PathGeometry item2 in list)
			{
				drawingContext.DrawGeometry(solidColorBrush, null, item2);
			}
	}

	private static PathGeometry GetPathGeometry(IReadOnlyList<Point> strokePolygon)
	{
		return new PathGeometry(new PathFigure[] { new PathFigure(strokePolygon[0], from x in strokePolygon.Skip(1)
			select new LineSegment(x, isStroked: true), closed: true) })
		{
			FillRule = FillRule.Nonzero
		};
	}

	public void End()
	{
		HasEndPoint = true;
		IsWriting = false;
		Children.Remove(_pathInk);
		_pathInk = null;
		InnerStroke = InnerStroke;
		InvalidateVisual();
	}

	public override IEnumerable<Element> CreateNewInkOnErased()
	{
		return ((IErasableInk)this).TempInkContainer.Distinct().Select((Stroke temp) =>
		{
			BeautifiedInk beautifiedInk = new BeautifiedInk(temp);
			beautifiedInk.SetInitializedLevelProperties(new InitializedLevelProperties(this, InsertAction.Before));
			if (HasStartPoint && temp.StylusPoints[0] == InnerStroke.StylusPoints[0])
			{
				beautifiedInk.HasStartPoint = true;
			}
			if (HasEndPoint)
			{
				StylusPointCollection stylusPoints = temp.StylusPoints;
				StylusPoint stylusPoint = stylusPoints[stylusPoints.Count - 1];
				StylusPointCollection stylusPoints2 = InnerStroke.StylusPoints;
				if (stylusPoint == stylusPoints2[stylusPoints2.Count - 1])
				{
					beautifiedInk.HasEndPoint = true;
				}
			}
			return beautifiedInk;
		}).ToList();
	}

	public void AddGeometry(PathGeometry pathGeometry)
	{
		if (IsWriting)
		{
			_pathInk.AddPath(pathGeometry);
		}
	}

	public void ReplaceGeometry(PathGeometry pathGeometry)
	{
		if (IsWriting)
		{
			_pathInk.ReplacePath(pathGeometry);
		}
	}

	BeautifiedInkSaveInfo ISavable<BeautifiedInkSaveInfo>.GetSaveInfo()
	{
		return new BeautifiedInkSaveInfo
		{
			Thickness = InnerStroke.DrawingAttributes.Width,
			Foreground = InnerStroke.DrawingAttributes.Color,
			Points = InnerStroke.StylusPoints,
			HasStartPoint = HasStartPoint,
			HasEndPoint = HasEndPoint
		};
	}

	void ISavable<BeautifiedInkSaveInfo>.SetSaveInfo(BeautifiedInkSaveInfo saveInfo)
	{
		InnerStroke = new Stroke(saveInfo.Points, new DrawingAttributes
		{
			Width = saveInfo.Thickness,
			Height = saveInfo.Thickness,
			Color = saveInfo.Foreground
		});
		HasStartPoint = saveInfo.HasStartPoint;
		HasEndPoint = saveInfo.HasEndPoint;
	}
}
}
