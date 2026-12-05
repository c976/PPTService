using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace PPTServiceUltra
{
	public class SlideItem : UserControl
	{
		public static readonly DependencyProperty IsPptThumbnailProperty = DependencyProperty.Register("IsPptThumbnail", typeof(string), typeof(SlideItem), new PropertyMetadata((object)null));

		public static readonly DependencyProperty IndexProperty = DependencyProperty.Register("Index", typeof(int), typeof(SlideItem), new PropertyMetadata(0));

		public static readonly DependencyProperty BitmapImageProperty = DependencyProperty.Register("BitmapImage", typeof(BitmapImage), typeof(SlideItem), new PropertyMetadata((object)null));

		/// <summary>
		/// 缩略图文件路径。位图**不**在创建时解码，
		/// 而是等这一项真正要显示时才解（见 EnsureBitmapLoaded）。
		/// </summary>
		public static readonly DependencyProperty ThumbnailPathProperty = DependencyProperty.Register("ThumbnailPath", typeof(string), typeof(SlideItem), new PropertyMetadata((object)null));

		/// <summary>缩略图文件路径（未解码）。</summary>
		public string ThumbnailPath
		{
			get
			{
				return (string)GetValue(ThumbnailPathProperty);
			}
			set
			{
				SetValue(ThumbnailPathProperty, value);
			}
		}

		/// <summary>
		/// 确保这一项的缩略图位图已解码。
		///
		/// 页数多的 PPT（几百页）若在建列表时一次性解码全部缩略图，
		/// 会把 UI 线程堵住几百毫秒到几秒，表现为工具栏卡顿无响应。
		/// 改成按需解码：只解当前可见/被选中的那几页。
		/// </summary>
		public void EnsureBitmapLoaded()
		{
			if (BitmapImage != null || string.IsNullOrEmpty(ThumbnailPath))
			{
				return;
			}
			BitmapImage image = LoadThumbnailBitmap(ThumbnailPath);
			if (image != null)
			{
				BitmapImage = image;
				IsPptThumbnail = "True";
			}
		}

		/// <summary>
		/// 载入缩略图位图。
		///
		/// 默认的 new BitmapImage(uri) 用的是 BitmapCacheOption.OnDemand ——
		/// **不缓存解码后的像素数据**，列表每次重绘/滚动都会重新解码，
		/// 页数多时在 UI 线程上反复解码，表现为工具栏与设置窗口卡顿。
		/// 改成 OnLoad：解码一次并缓存，之后渲染直接复用。
		/// Freeze 让它成为不可变对象，便于跨线程使用。
		/// </summary>
		private static BitmapImage LoadThumbnailBitmap(string filePath)
		{
			try
			{
				BitmapImage bitmap = new BitmapImage();
				bitmap.BeginInit();
				bitmap.CacheOption = BitmapCacheOption.OnLoad;
				bitmap.UriSource = new Uri(filePath);
				bitmap.EndInit();
				bitmap.Freeze();
				return bitmap;
			}
			catch
			{
				return null;
			}
		}

		public string IsPptThumbnail
		{
			get
			{
				return (string)GetValue(IsPptThumbnailProperty);
			}
			set
			{
				SetValue(IsPptThumbnailProperty, value);
			}
		}

		public int Index
		{
			get
			{
				return (int)GetValue(IndexProperty);
			}
			set
			{
				SetValue(IndexProperty, value);
			}
		}

		public BitmapImage BitmapImage
		{
			get
			{
				return (BitmapImage)GetValue(BitmapImageProperty);
			}
			set
			{
				SetValue(BitmapImageProperty, value);
			}
		}
	}
}
