using PPTServiceUltra.Ink.Core.InkBeautify;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using PPTServiceUltra.Ink.Core.IO;
using PPTServiceUltra.Paint.Framework;
using PPTServiceUltra.Paint.Framework.Operations;
using PPTServiceUltra.Paint.Framework.Settings;
using PPTServiceUltra.Paint.Settings;

namespace PPTServiceUltra.Paint.Inks
{

public class BeautifiedInkMode : WritingPenMode
{
	private readonly Canvas _inkPanel = new Canvas();

	private readonly WidthBeautifier _widthBeautifier = new WidthBeautifier();

	private Dictionary<int, BeautifiedInk> TouchIdToInkDictionary { get; } = new Dictionary<int, BeautifiedInk>();

	private InkBoardSettings InkBoardSettings => CurrentSlide.GetSettings<InkBoardSettings>();

	protected override void OnDeviceDown(ModeInputEventArgs e)
	{
		BeautifiedInk orCreateInk = GetOrCreateInk(e);
		Stroke innerStroke = orCreateInk.InnerStroke;
		StylusPoint stylusPoint = e.GetStylusPoints().First();
		int timestamp = e.OriginEventArgs.Timestamp;
		float pressureFactor = stylusPoint.PressureFactor;
		PointWithWidth? discarded;
		bool isAdd;
		StylusPoint[] array = BeautifierInk(e, stylusPoint, timestamp, pressureFactor, PointerStatus.PointerStatusDown, innerStroke.DrawingAttributes.Width, out discarded, out isAdd);
		if (array.Length != 0)
		{
			PathGeometry pathGeometry = new PathGeometry
			{
				Figures = new PathFigureCollection(new PathFigure[] { new PathFigure
				{
					StartPoint = new Point(array.First().X, array.First().Y),
					Segments = new PathSegmentCollection(from point in array.Skip(1)
						select new LineSegment(new Point(point.X, point.Y), isStroked: true))
				} })
			};
			if (isAdd)
			{
				orCreateInk.AddGeometry(pathGeometry);
			}
			else
			{
				orCreateInk.ReplaceGeometry(pathGeometry);
			}
		}
		base.OnDeviceDown(e);
	}

	protected override void OnDeviceMove(ModeInputEventArgs e)
	{
		BeautifiedInk orCreateInk = GetOrCreateInk(e);
		Stroke innerStroke = orCreateInk.InnerStroke;
		StylusPoint stylusPoint = e.GetStylusPoints().First();
		int timestamp = e.OriginEventArgs.Timestamp;
		float pressureFactor = stylusPoint.PressureFactor;
		PointWithWidth? pointWithWidth;
		bool isAdd;
		StylusPoint[] array = BeautifierInk(e, stylusPoint, timestamp, pressureFactor, PointerStatus.PointerStatusMove, innerStroke.DrawingAttributes.Width, out pointWithWidth, out isAdd);
		if (pointWithWidth.HasValue)
		{
			if (innerStroke.StylusPoints.Count == 1)
			{
				innerStroke.StylusPoints[0] = new StylusPoint(innerStroke.StylusPoints[0].X, innerStroke.StylusPoints[0].Y, (float)(pointWithWidth.Value.Width / innerStroke.DrawingAttributes.Width));
			}
			innerStroke.StylusPoints.Add(new StylusPoint(pointWithWidth.Value.X, pointWithWidth.Value.Y, (float)(pointWithWidth.Value.Width / innerStroke.DrawingAttributes.Width)));
		}
		if (array.Length != 0)
		{
			PathGeometry pathGeometry = new PathGeometry
			{
				Figures = new PathFigureCollection(new PathFigure[] { new PathFigure
				{
					StartPoint = new Point(array.First().X, array.First().Y),
					Segments = new PathSegmentCollection(from point in array.Skip(1)
						select new LineSegment(new Point(point.X, point.Y), isStroked: true))
				} })
			};
			if (isAdd)
			{
				orCreateInk.AddGeometry(pathGeometry);
			}
			else
			{
				orCreateInk.ReplaceGeometry(pathGeometry);
			}
		}
		base.OnDeviceMove(e);
	}

	protected override void OnDeviceUp(ModeInputEventArgs e)
	{
		BeautifiedInk orCreateInk = GetOrCreateInk(e);
		Stroke innerStroke = orCreateInk.InnerStroke;
		StylusPoint stylusPoint = e.GetStylusPoints().First();
		int timestamp = e.OriginEventArgs.Timestamp;
		float pressureFactor = stylusPoint.PressureFactor;
		PointWithWidth? pointWithWidth;
		bool isAdd;
		StylusPoint[] array = BeautifierInk(e, stylusPoint, timestamp, pressureFactor, PointerStatus.PointerStatusUp, innerStroke.DrawingAttributes.Width, out pointWithWidth, out isAdd);
		if (pointWithWidth.HasValue)
		{
			innerStroke.StylusPoints.Add(new StylusPoint(pointWithWidth.Value.X, pointWithWidth.Value.Y, (float)(pointWithWidth.Value.Width / innerStroke.DrawingAttributes.Width)));
		}
		if (array.Length != 0)
		{
			PathGeometry pathGeometry = new PathGeometry
			{
				Figures = new PathFigureCollection(new PathFigure[] { new PathFigure
				{
					StartPoint = new Point(array.First().X, array.First().Y),
					Segments = new PathSegmentCollection(from point in array.Skip(1)
						select new LineSegment(new Point(point.X, point.Y), isStroked: true))
				} })
			};
			if (isAdd)
			{
				orCreateInk.AddGeometry(pathGeometry);
			}
			else
			{
				orCreateInk.ReplaceGeometry(pathGeometry);
			}
		}
		orCreateInk.End();
		_inkPanel.Children.Remove(orCreateInk);
		CurrentSlide.Add(orCreateInk);
		Board.GetUndoRedoProvider(CurrentSlide)?.Insert(new AddElementsOperation(CurrentSlide, orCreateInk));
		TouchIdToInkDictionary.Remove(e.Id);
		base.OnDeviceUp(e);
	}

	private StylusPoint[] BeautifierInk(ModeInputEventArgs e, StylusPoint stylusPoint, int timestamp, float pressureFactor, PointerStatus pointerStatusDown, double thickness, out PointWithWidth? pointWithWidth, out bool isAdd)
	{
		InkPoint inputPoint = new InkPoint(new Point(stylusPoint.X, stylusPoint.Y), timestamp, pressureFactor, e.Id, pointerStatusDown);
		OutPoint[] array;
		OutPoint[] array2;
		var result = _widthBeautifier.AddPoint(thickness, inputPoint, out pointWithWidth);
		array = result.Item1;
		array2 = result.Item2;
		isAdd = result.Item3;
		return (isAdd ? array : array2).Select((OutPoint outPoint) => new StylusPoint(outPoint.Point.X, outPoint.Point.Y, outPoint.Width)).ToArray();
	}

	protected override void OnInputStarting(ModeInputEventArgs e)
	{
		base.OnInputStarting(e);
		if (TouchIdToInkDictionary.Count > 0)
		{
			Log.Warn("[BeautifiedInkMode] Input 开始时，TouchIdToInkDictionary 不为空。");
			TouchIdToInkDictionary.Clear();
		}
	}

	protected override void OnInputCompleted(ModeInputEventArgs e)
	{
		base.OnInputCompleted(e);
	}

	protected override void OnSwitchOn()
	{
		CurrentSlide.AddUtilities(_inkPanel);
	}

	protected override void OnSwitchOff()
	{
		TouchIdToInkDictionary.Clear();
		_widthBeautifier.Clear();
		CurrentSlide.RemoveUtilities(_inkPanel);
		_inkPanel.Children.Clear();
	}

	private BeautifiedInk GetOrCreateInk(ModeInputEventArgs e)
	{
		int id = e.Id;
		BeautifiedInk value;
		if (TouchIdToInkDictionary.TryGetValue(id, out value))
		{
			return value;
		}
		value = new BeautifiedInk(new CombinedStroke(new StylusPointCollection(new Point[1] { e.Position }), new DrawingAttributes
		{
			Color = InkBoardSettings.InkColor,
			Width = InkBoardSettings.InkThickness * 2.0,
			Height = InkBoardSettings.InkThickness * 2.0
		}), isWriting: true);
		_inkPanel.Children.Add(value);
		TouchIdToInkDictionary[id] = value;
		return value;
	}
}
}
