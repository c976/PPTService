using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PPTServiceUltra.Collection;

namespace PPTServiceUltra
{
    public partial class SettingsWindow : Window
    {
        private ObservableCollection<ToolbarItemVm> _items;

        // 初始化（含 XAML 解析时 Slider.ValueChanged）/ 恢复默认时批量改控件值，
        // 期间不能触发「即时保存」。字段初始为 true，覆盖 InitializeComponent 阶段。
        private bool _loading = true;

        private ToolbarItemVm _dragItem;
        private Point _dragStartPoint;

        // 触控拖动排序：WPF 的 OLE 拖放（DragDrop.DoDragDrop）在触摸下不可靠，
        // 触摸路径改为直接按触点命中的行重排集合，不经过拖放。
        private bool _touchDragging;
        private ToolbarItemVm _touchDragItem;
        private Point _touchStartPoint;

        // 下拉框用「索引 <-> 配置值」映射，避免 SelectedValuePath 在内联 ComboBoxItem
        // 上偶发匹配不到、导致保存时把用户设置重置成默认值。
        private static readonly string[] ThemeValues = { "Light", "Dark", "System" };
        private static readonly string[] PagePosValues = { "Default", "Bottom", "Both", "None" };
        private static readonly string[] InvokeModeValues =
        {
            UserConfig.InvokeModeAuto, UserConfig.InvokeModeCom, UserConfig.InvokeModeComPlus,
            UserConfig.InvokeModeRot, UserConfig.InvokeModeWinEvent
        };

        private static int ValueIndex(string[] values, string value)
        {
            int i = Array.IndexOf(values, value);
            return i >= 0 ? i : 0;
        }

        private static string ValueAt(string[] values, int index, string fallback)
        {
            return (index >= 0 && index < values.Length) ? values[index] : fallback;
        }

        /// <summary>
        /// 从 PE 文件头读取编译时间（TimeDateStamp）。
        ///
        /// 偏移 0x3C 是 e_lfanew（PE 头偏移）；PE 头起始是 "PE\0\0"（4 字节），
        /// 再跳过 COFF File Header 的 Machine(2)+NumberOfSections(2)，
        /// 接下来的 4 字节就是 TimeDateStamp（自 1970-01-01 UTC 起的秒数）。
        ///
        /// 用文件时间不可靠（安装时复制会改写），PE 头时间戳是链接器写入的
        /// 真实编译时刻，正是设置窗口要显示的「编译时间」。
        /// 读不到（非 PE/损坏/时间为 0）时返回 null，调用方显示「未知」。
        /// </summary>
        private static DateTime? GetPeBuildTime(string fileName)
        {
            try
            {
                using (BinaryReader reader = new BinaryReader(new FileStream(fileName, FileMode.Open, FileAccess.Read)))
                {
                    reader.BaseStream.Seek(0x3C, SeekOrigin.Begin);
                    int peOffset = reader.ReadInt32();
                    if (peOffset <= 0)
                    {
                        return null;
                    }
                    reader.BaseStream.Seek(peOffset, SeekOrigin.Begin);
                    uint peSignature = reader.ReadUInt32();
                    if (peSignature != 0x00004550) // "PE\0\0" 小端
                    {
                        return null;
                    }
                    // 跳过 Machine(2) + NumberOfSections(2)
                    reader.BaseStream.Seek(4, SeekOrigin.Current);
                    int timestamp = reader.ReadInt32();
                    if (timestamp <= 0)
                    {
                        return null;
                    }
                    return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                        .AddSeconds(timestamp).ToLocalTime();
                }
            }
            catch
            {
                return null;
            }
        }

        public SettingsWindow()
        {
            InitializeComponent();
            // 版本号后面附上编译时间：直接读本程序集 PE 头的 TimeDateStamp
            // （链接器写入的真实编译时刻，不受安装时文件复制时间影响）。
            DateTime? buildTime = GetPeBuildTime(Assembly.GetExecutingAssembly().Location);
            string buildTimeText = buildTime.HasValue
                ? buildTime.Value.ToString("yyyy-MM-dd HH:mm:ss")
                : "未知";
            VersionTextBlock.Text = "版本 " + GitVersionInfo.InformationalVersion +
                " " + buildTimeText;
            // 窗口级捕获所有复选框与下拉框变更（含 DataTemplate 里的 CheckBox），
            // 一处接线即可覆盖全部设置项，改动即时保存并下发。
            AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(SettingChanged));
            AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(SettingChanged));
            AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(SelectionSettingChanged));
            // 下拉列表是独立 HWND，不会继承本窗口的 Topmost，会被全屏遮罩盖住，
            // 点击全落在遮罩上导致「要点好几下才弹出来」。这里把弹层提到最前。
            Loaded += delegate
            {
                MakePopupTopmost(PptInvokeModeComboBox);
                MakePopupTopmost(ThemeComboBox);
                MakePopupTopmost(PageTurningPositionComboBox);
            };
            _loading = true;
            try
            {
                LoadFromConfig();
            }
            finally
            {
                _loading = false;
            }
        }

        private void SettingChanged(object sender, RoutedEventArgs e)
        {
            if (!_loading)
            {
                SaveAndApply();
            }
        }

        /// <summary>
        /// ComboBox 的下拉弹层是独立顶层窗口，不会继承设置窗口的 Topmost，
        /// 会被全屏半透明遮罩盖住——点击落到遮罩上，表现为「要点好几下才弹出」。
        /// 这里在弹层打开时把它提到最前，并补一次前台激活。
        /// </summary>
        private static void MakePopupTopmost(ComboBox comboBox)
        {
            if (comboBox == null)
            {
                return;
            }
            try
            {
                System.Windows.Controls.Primitives.Popup popup =
                    comboBox.Template.FindName("PART_Popup", comboBox) as System.Windows.Controls.Primitives.Popup;
                if (popup == null)
                {
                    return;
                }
                EventHandler opened = delegate
                {
                    try
                    {
                        IntPtr handle = FindPopupHandle(popup);
                        if (handle != IntPtr.Zero)
                        {
                            // HWND_TOPMOST = -1
                            // SWP_NOACTIVATE(0x10) | SWP_NOMOVE(0x2) | SWP_NOSIZE(0x1) | SWP_SHOWWINDOW(0x40) = 0x53
                            //
                            // 必须带 SWP_NOACTIVATE：SetWindowPos 默认会激活目标窗口，
                            // 触控下弹层刚打开、手指还没抬起时焦点就被抢走，
                            // 随后 TouchUp 落到弹层时状态已乱 → 弹层直接收起、选项点不中。
                            // 置顶即可解决「被全屏遮罩盖住、要点好几下才弹出来」的问题，
                            // 无需激活窗口。
                            WindowsApi.SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, 0x0053);
                            // 不要再调 SetForegroundWindow：那会显式抢走焦点，
                            // 在触控下同样导致弹层收起、选项无法选中（鼠标下正常、触控下失效）。
                            // 键盘焦点由 WPF 的 Popup 自身管理，不依赖这里激活。
                        }
                    }
                    catch
                    {
                        // 提层失败不影响下拉使用。
                    }
                };
                popup.Opened += opened;
            }
            catch
            {
                // 模板里没有 PART_Popup 时忽略。
            }
        }

        private static IntPtr FindPopupHandle(System.Windows.Controls.Primitives.Popup popup)
        {
            try
            {
                if (popup.Child == null)
                {
                    return IntPtr.Zero;
                }
                HwndSource source = PresentationSource.FromVisual(popup.Child) as HwndSource;
                if (source != null)
                {
                    return source.Handle;
                }
            }
            catch
            {
                // 弹层还没创建时拿不到句柄。
            }
            return IntPtr.Zero;
        }

        private void SelectionSettingChanged(object sender, SelectionChangedEventArgs e)
        {
            SettingChanged(sender, e);
        }

        /// <summary>
        /// 透明度滑条：拖动过程中即时改写画刷，不重排工具栏 / 翻页按钮。
        /// 只保存配置并刷新主题，避免每个 1% 步进都走一遍完整 ApplyCurrent。
        /// </summary>
        private void ToolbarOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            int value = (int)Math.Round(ToolbarOpacitySlider.Value);
            if (ToolbarOpacityValueTextBlock != null)
            {
                ToolbarOpacityValueTextBlock.Text = value + "%";
            }
            if (_loading)
            {
                return;
            }
            UserConfig cfg = BuildConfig();
            UserConfigManager.Save(cfg);
            ThemeManager.Apply(cfg);
        }

        // 当前正在拖滑条的触点：只响应这一个触点，避免多指同时命中导致数值跳动。
        private TouchDevice _opacityTouchDevice;

        /// <summary>
        /// 滑条触控支持：原生 Slider 只有按在 Thumb 上才能拖，触控下很难命中。
        /// 这里在整条轨道上捕获触摸，按触点 X 直接换算 Value，
        /// 因此在条上任意位置按下并滑动都能调节；鼠标仍走原生 Thumb / 点击跳转。
        /// </summary>
        private void ToolbarOpacitySlider_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            Slider slider = sender as Slider;
            if (slider == null)
            {
                return;
            }
            _opacityTouchDevice = e.TouchDevice;
            try
            {
                slider.CaptureTouch(e.TouchDevice);
            }
            catch (ArgumentException)
            {
                // 触点已被其它元素捕获时不重复捕获；下面的按位置换算仍然有效。
            }
            SetOpacityFromTouch(slider, e);
            e.Handled = true;
        }

        private void ToolbarOpacitySlider_PreviewTouchMove(object sender, TouchEventArgs e)
        {
            if (_opacityTouchDevice != e.TouchDevice)
            {
                return;
            }
            SetOpacityFromTouch(sender as Slider, e);
            e.Handled = true;
        }

        private void ToolbarOpacitySlider_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            if (_opacityTouchDevice != e.TouchDevice)
            {
                return;
            }
            Slider slider = sender as Slider;
            if (slider != null)
            {
                try
                {
                    slider.ReleaseTouchCapture(e.TouchDevice);
                }
                catch (ArgumentException)
                {
                    // 捕获已由系统释放。
                }
            }
            _opacityTouchDevice = null;
            e.Handled = true;
        }

        private static void SetOpacityFromTouch(Slider slider, TouchEventArgs e)
        {
            if (slider == null || slider.ActualWidth <= 0.0)
            {
                return;
            }
            Point pos = e.GetTouchPoint(slider).Position;
            // 扣除 Thumb 半宽，保证两端能取到 20% / 100% 两个端点。
            const double thumbWidth = 16.0;
            double usable = Math.Max(1.0, slider.ActualWidth - thumbWidth);
            double ratio = (pos.X - thumbWidth / 2.0) / usable;
            ratio = Math.Max(0.0, Math.Min(1.0, ratio));
            slider.Value = slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
        }

        /// <summary>任何改动立即写入配置并应用到运行中的界面，无需「确定 / 应用」。</summary>
        private void SaveAndApply()
        {
            UserConfig cfg = BuildConfig();
            UserConfigManager.Save(cfg);
            UserConfigManager.ApplyCurrent();
        }

        private void LoadFromConfig()
        {
            UserConfig cfg = UserConfigManager.Load();
            _items = new ObservableCollection<ToolbarItemVm>();
            foreach (ToolbarButtonSetting b in cfg.ToolbarButtons)
            {
                _items.Add(new ToolbarItemVm { Id = b.Id, Name = ToolbarName(b.Id), IsVisible = b.Visible });
            }
            ToolbarListBox.ItemsSource = _items;
            QrCodeCheckBox.IsChecked = cfg.ShowQrCode;
            ShowSettingsCheckBox.IsChecked = cfg.ShowSettingsButton;
            ShowCollapseButtonCheckBox.IsChecked = cfg.ShowCollapseButton;
            ShowLoadingCheckBox.IsChecked = cfg.ShowLoadingSpinner;
            DisableImeDuringShowCheckBox.IsChecked = cfg.DisableImeDuringShow;
            EnableSelfAnnotationCheckBox.IsChecked = cfg.UseSelfAnnotation;
            AutoFadePageButtonsCheckBox.IsChecked = cfg.AutoFadePageButtons;
            // 开关文案是「批注窗口附着PPT放映窗口」：勾选=附着(LegacyTopmostWindow=false)，
            // 取消勾选=全局置顶(true)。配置字段语义不变，仅在 UI 层反转。
            LegacyTopmostWindowCheckBox.IsChecked = !cfg.LegacyTopmostWindow;
            PptInvokeModeComboBox.SelectedIndex = ValueIndex(InvokeModeValues, cfg.PptInvokeMode);
            ThemeComboBox.SelectedIndex = ValueIndex(ThemeValues, cfg.Theme);
            PageTurningPositionComboBox.SelectedIndex = ValueIndex(PagePosValues, cfg.PageTurningPosition);
            ToolbarOpacitySlider.Value = UserConfig.NormalizeToolbarOpacity(cfg.ToolbarOpacity);
            ToolbarOpacityValueTextBlock.Text = (int)ToolbarOpacitySlider.Value + "%";
        }

        private static string ToolbarName(string id)
        {
            switch (id)
            {
                case "Select": return "选择";
                case "Pen": return "画笔";
                case "Rubber": return "橡皮";
                case "Undo": return "撤销";
                case "Redo": return "还原";
                case "Magnifier": return "放大镜";
                case "InnerBoard": return "板中板";
                default: return id;
            }
        }

        private void MoveUp_Click(object sender, RoutedEventArgs e)
        {
            ToolbarItemVm vm = (sender as Button)?.Tag as ToolbarItemVm;
            if (vm == null)
            {
                return;
            }
            int i = _items.IndexOf(vm);
            if (i > 0)
            {
                _items.Move(i, i - 1);
                SaveAndApply();
            }
        }

        private void MoveDown_Click(object sender, RoutedEventArgs e)
        {
            ToolbarItemVm vm = (sender as Button)?.Tag as ToolbarItemVm;
            if (vm == null)
            {
                return;
            }
            int i = _items.IndexOf(vm);
            if (i >= 0 && i < _items.Count - 1)
            {
                _items.Move(i, i + 1);
                SaveAndApply();
            }
        }

        #region 鼠标拖拽排序

        private void ToolbarListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_touchDragging)
            {
                return;
            }
            if (IsInteractiveChild(e.OriginalSource as DependencyObject))
            {
                return;
            }
            _dragItem = GetItemFromSource(e.OriginalSource) ?? (ToolbarListBox.SelectedItem as ToolbarItemVm);
            _dragStartPoint = e.GetPosition(null);
        }

        private void ToolbarListBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (_touchDragging || _dragItem == null)
            {
                return;
            }
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _dragItem = null;
                return;
            }
            Point pos = e.GetPosition(null);
            if (Math.Abs(pos.X - _dragStartPoint.X) > 5 || Math.Abs(pos.Y - _dragStartPoint.Y) > 5)
            {
                DragDrop.DoDragDrop(ToolbarListBox, _dragItem, DragDropEffects.Move);
                _dragItem = null;
            }
        }

        private void ToolbarListBox_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        private void ToolbarListBox_Drop(object sender, DragEventArgs e)
        {
            ToolbarItemVm target = GetItemFromSource(e.OriginalSource);
            if (_dragItem != null && target != null && target != _dragItem)
            {
                int oldIndex = _items.IndexOf(_dragItem);
                int newIndex = _items.IndexOf(target);
                if (oldIndex >= 0 && newIndex >= 0)
                {
                    _items.Move(oldIndex, newIndex);
                    SaveAndApply();
                }
            }
            _dragItem = null;
            e.Handled = true;
        }

        #endregion

        #region 触控拖动排序

        private void ToolbarListBox_PreviewTouchDown(object sender, TouchEventArgs e)
        {
            if (IsInteractiveChild(e.OriginalSource as DependencyObject))
            {
                _touchDragItem = null;
                return;
            }
            _touchDragItem = GetItemFromSource(e.OriginalSource) ?? (ToolbarListBox.SelectedItem as ToolbarItemVm);
            _touchStartPoint = e.GetTouchPoint(ToolbarListBox).Position;
            _touchDragging = _touchDragItem != null;
        }

        private void ToolbarListBox_PreviewTouchMove(object sender, TouchEventArgs e)
        {
            if (!_touchDragging || _touchDragItem == null)
            {
                return;
            }
            Point pos = e.GetTouchPoint(ToolbarListBox).Position;
            if (Math.Abs(pos.Y - _touchStartPoint.Y) < 10)
            {
                return;
            }
            ToolbarItemVm target = null;
            VisualTreeHelper.HitTest(ToolbarListBox, null, delegate (HitTestResult result)
            {
                DependencyObject dep = result.VisualHit;
                while (dep != null && !(dep is ListBoxItem))
                {
                    dep = VisualTreeHelper.GetParent(dep);
                }
                target = (dep as ListBoxItem)?.DataContext as ToolbarItemVm;
                return HitTestResultBehavior.Stop;
            }, new PointHitTestParameters(pos));
            if (target != null && target != _touchDragItem)
            {
                int oldIndex = _items.IndexOf(_touchDragItem);
                int newIndex = _items.IndexOf(target);
                if (oldIndex >= 0 && newIndex >= 0)
                {
                    _items.Move(oldIndex, newIndex);
                    // 更新基准点，允许一次长按拖动连续跨多行。
                    _touchStartPoint = pos;
                    SaveAndApply();
                }
            }
            e.Handled = true;
        }

        private void ToolbarListBox_PreviewTouchUp(object sender, TouchEventArgs e)
        {
            _touchDragItem = null;
            _touchDragging = false;
        }

        #endregion

        private ToolbarItemVm GetItemFromSource(object originalSource)
        {
            DependencyObject dep = originalSource as DependencyObject;
            while (dep != null && !(dep is ListBoxItem))
            {
                dep = VisualTreeHelper.GetParent(dep);
            }
            ListBoxItem item = dep as ListBoxItem;
            if (item != null)
            {
                return item.DataContext as ToolbarItemVm;
            }
            return null;
        }

        private static bool IsInteractiveChild(DependencyObject dep)
        {
            while (dep != null)
            {
                if (dep is CheckBox || dep is Button)
                {
                    return true;
                }
                dep = VisualTreeHelper.GetParent(dep);
            }
            return false;
        }

        private UserConfig BuildConfig()
        {
            UserConfig cfg = new UserConfig();
            foreach (ToolbarItemVm vm in _items)
            {
                cfg.ToolbarButtons.Add(new ToolbarButtonSetting { Id = vm.Id, Visible = vm.IsVisible });
            }
            cfg.ShowQrCode = QrCodeCheckBox.IsChecked == true;
            cfg.ShowSettingsButton = ShowSettingsCheckBox.IsChecked == true;
            cfg.ShowCollapseButton = ShowCollapseButtonCheckBox.IsChecked == true;
            cfg.ShowLoadingSpinner = ShowLoadingCheckBox.IsChecked == true;
            cfg.DisableImeDuringShow = DisableImeDuringShowCheckBox.IsChecked == true;
            cfg.UseSelfAnnotation = EnableSelfAnnotationCheckBox.IsChecked == true;
            cfg.AutoFadePageButtons = AutoFadePageButtonsCheckBox.IsChecked == true;
            // 勾选「附着PPT放映窗口」= 旧置顶开关关闭；取消勾选才启用全局置顶。
            cfg.LegacyTopmostWindow = LegacyTopmostWindowCheckBox.IsChecked != true;
            cfg.PptInvokeMode = ValueAt(InvokeModeValues, PptInvokeModeComboBox.SelectedIndex, UserConfig.InvokeModeAuto);
            cfg.Theme = ValueAt(ThemeValues, ThemeComboBox.SelectedIndex, ThemeManager.ThemeLight);
            cfg.PageTurningPosition = ValueAt(PagePosValues, PageTurningPositionComboBox.SelectedIndex, "Default");
            cfg.ToolbarOpacity = UserConfig.NormalizeToolbarOpacity(
                (int)Math.Round(ToolbarOpacitySlider.Value));
            return cfg;
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            UserConfig def = UserConfigManager.CreateDefault();
            _loading = true;
            try
            {
                _items.Clear();
                foreach (ToolbarButtonSetting b in def.ToolbarButtons)
                {
                    _items.Add(new ToolbarItemVm { Id = b.Id, Name = ToolbarName(b.Id), IsVisible = b.Visible });
                }
                QrCodeCheckBox.IsChecked = def.ShowQrCode;
                ShowSettingsCheckBox.IsChecked = def.ShowSettingsButton;
                ShowCollapseButtonCheckBox.IsChecked = def.ShowCollapseButton;
                ShowLoadingCheckBox.IsChecked = def.ShowLoadingSpinner;
                DisableImeDuringShowCheckBox.IsChecked = def.DisableImeDuringShow;
                EnableSelfAnnotationCheckBox.IsChecked = def.UseSelfAnnotation;
                AutoFadePageButtonsCheckBox.IsChecked = def.AutoFadePageButtons;
                LegacyTopmostWindowCheckBox.IsChecked = !def.LegacyTopmostWindow;
                PptInvokeModeComboBox.SelectedIndex = ValueIndex(InvokeModeValues, def.PptInvokeMode);
                ThemeComboBox.SelectedIndex = ValueIndex(ThemeValues, def.Theme);
                PageTurningPositionComboBox.SelectedIndex = ValueIndex(PagePosValues, def.PageTurningPosition);
                ToolbarOpacitySlider.Value = def.ToolbarOpacity;
                ToolbarOpacityValueTextBlock.Text = def.ToolbarOpacity + "%";
            }
            finally
            {
                _loading = false;
            }
            SaveAndApply();
        }

        /// <summary>
        /// 手动收集入口：让用户自己选择保存位置，只有此时才把内存中的事件缓存写成文件。
        /// 事件收集不改变任何设置，也不参与 SaveAndApply。
        /// </summary>
        private void ExportEvents_Click(object sender, RoutedEventArgs e)
        {
            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "生成事件诊断信息",
                Filter = "日志文件 (*.log)|*.log",
                DefaultExt = "log",
                FileName = "PPTServiceUltra-诊断信息-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log"
            };
            bool accepted;
            // 输入文件名等文本场景：临时恢复本程序窗口的 IME，关闭后重新禁用。
            ImeController.EnterTyping();
            try
            {
                accepted = dialog.ShowDialog() == true;
            }
            finally
            {
                ImeController.LeaveTyping();
            }
            if (!accepted)
            {
                return;
            }
            int count;
            bool ok = FridayReporter.TryExportEvents(dialog.FileName, out count);
            if (ok)
            {
                MessageBox.Show("已生成诊断信息（" + count + " 条事件）：\n" + dialog.FileName,
                    "生成事件诊断信息", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show("生成失败，请检查目标路径是否可写。",
                    "生成事件诊断信息", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = e.Uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch { }
            e.Handled = true;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            // 改动已即时保存，这里只关窗口；不用 DialogResult/IsCancel，
            // 避免与 WPF 内建的关闭逻辑重复触发。
            Close();
        }
    }

    public class ToolbarItemVm : INotifyPropertyChanged
    {
        private bool _isVisible;

        public string Id { get; set; }

        public string Name { get; set; }

        public bool IsVisible
        {
            get { return _isVisible; }
            set
            {
                if (_isVisible != value)
                {
                    _isVisible = value;
                    OnPropertyChanged("IsVisible");
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged(string name)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
