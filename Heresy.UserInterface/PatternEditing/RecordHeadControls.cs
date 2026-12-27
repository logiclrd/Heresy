using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Avalonia;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

using Heresy.UserInterface.Images;

namespace Heresy.UserInterface.PatternEditing;

public class RecordHeadControls : UserControl
{
	public static readonly StyledProperty<PatternInputMode> ButtonStateProperty =
		AvaloniaProperty.Register<RecordHeadControls, PatternInputMode>(nameof(ButtonState), PatternInputMode.Pause);

	public static readonly RoutedEvent<RoutedEventArgs> StopClickEvent =
		RoutedEvent.Register<RecordHeadControls, RoutedEventArgs>(nameof(StopClick), RoutingStrategies.Bubble);
	public static readonly RoutedEvent<RoutedEventArgs> PauseClickEvent =
		RoutedEvent.Register<RecordHeadControls, RoutedEventArgs>(nameof(PauseClick), RoutingStrategies.Bubble);
	public static readonly RoutedEvent<RoutedEventArgs> RecordClickEvent =
		RoutedEvent.Register<RecordHeadControls, RoutedEventArgs>(nameof(RecordClick), RoutingStrategies.Bubble);
	public static readonly RoutedEvent<RoutedEventArgs> PlayClickEvent =
		RoutedEvent.Register<RecordHeadControls, RoutedEventArgs>(nameof(PlayClick), RoutingStrategies.Bubble);
	public static readonly RoutedEvent<RoutedEventArgs> BridgeClickEvent =
		RoutedEvent.Register<RecordHeadControls, RoutedEventArgs>(nameof(BridgeClick), RoutingStrategies.Bubble);

	/// <summary>Resting controls remain available without a recording transport.</summary>
	public bool MovingEnabled
	{
		get => tbRecord.IsEnabled;
		set
		{
			tbRecord.IsEnabled = tbPlay.IsEnabled = tbBridge.IsEnabled = value;
			UpdateButtonColours();
		}
	}

	public PatternInputMode ButtonState
	{
		get => GetValue(ButtonStateProperty);
		set => SetValue(ButtonStateProperty, value);
	}

	public event EventHandler<RoutedEventArgs> StopClick
	{
		add => AddHandler(StopClickEvent, value);
		remove => RemoveHandler(StopClickEvent, value);
	}

	public event EventHandler<RoutedEventArgs> PauseClick
	{
		add => AddHandler(PauseClickEvent, value);
		remove => RemoveHandler(PauseClickEvent, value);
	}

	public event EventHandler<RoutedEventArgs> RecordClick
	{
		add => AddHandler(RecordClickEvent, value);
		remove => RemoveHandler(RecordClickEvent, value);
	}

	public event EventHandler<RoutedEventArgs> PlayClick
	{
		add => AddHandler(PlayClickEvent, value);
		remove => RemoveHandler(PlayClickEvent, value);
	}

	public event EventHandler<RoutedEventArgs> BridgeClick
	{
		add => AddHandler(BridgeClickEvent, value);
		remove => RemoveHandler(BridgeClickEvent, value);
	}

	Grid grdLayout;

	Viewbox vbStop;
	Viewbox vbPause;
	Viewbox vbRecord;
	Viewbox vbPlay;

	ManualToggleSetButton tbStop;

	ManualToggleSetButton tbPause;

	ManualToggleSetButton tbRecord;
	ManualToggleSetButton tbPlay;
	ManualToggleSetButton tbBridge;

	Stop imgStop;
	Pause imgPause;
	Record imgRecord;
	Play imgPlay;

	static IBrush s_lightThemeRed = new SolidColorBrush(Color.FromRgb(0x80, 0x00, 0x00));
	static IBrush s_lightThemeGreen = new SolidColorBrush(Color.FromRgb(0x00, 0x80, 0x00));
	static IBrush s_lightThemeRedActive = new SolidColorBrush(Color.FromRgb(0xD0, 0x00, 0x00));
	static IBrush s_lightThemeGreenActive = new SolidColorBrush(Color.FromRgb(0x00, 0xD0, 0x00));

	static IBrush s_darkThemeRed = new SolidColorBrush(Color.FromRgb(0xC0, 0x00, 0x00));
	static IBrush s_darkThemeGreen = new SolidColorBrush(Color.FromRgb(0x00, 0xC0, 0x00));
	static IBrush s_darkThemeRedActive = new SolidColorBrush(Color.FromRgb(0xF0, 0x00, 0x00));
	static IBrush s_darkThemeGreenActive = new SolidColorBrush(Color.FromRgb(0x00, 0xF0, 0x00));

	public RecordHeadControls()
	{
		InitializeControl();

		IsEnabled = false;
		UpdateButtonStates();
	}

	class ManualToggleSetButton : ToggleButton
	{
		static readonly FluentTheme s_theme = new FluentTheme();

		bool _roundTopLeftCorner = true;
		bool _roundTopRightCorner = true;
		bool _roundBottomLeftCorner = true;
		bool _roundBottomRightCorner = true;

		public bool RoundTopLeftCorner
		{
			get => _roundTopLeftCorner;
			set { _roundTopLeftCorner = value; UpdateCornerRadius(); }
		}

		public bool RoundTopRightCorner
		{
			get => _roundTopRightCorner;
			set { _roundTopRightCorner = value; UpdateCornerRadius(); }
		}

		public bool RoundBottomLeftCorner
		{
			get => _roundBottomLeftCorner;
			set { _roundBottomLeftCorner = value; UpdateCornerRadius(); }
		}

		public bool RoundBottomRightCorner
		{
			get => _roundBottomRightCorner;
			set { _roundBottomRightCorner = value; UpdateCornerRadius(); }
		}

		void UpdateCornerRadius()
		{
			double cornerRadius = 3;

			if (s_theme.TryGetResource("ControlCornerRadius", ActualThemeVariant, out var resource)
			 && (resource is CornerRadius themeCornerRadius))
				cornerRadius = themeCornerRadius.TopLeft; // assume uniform

			CornerRadius = new CornerRadius(
				RoundTopLeftCorner ? cornerRadius : 0,
				RoundTopRightCorner ? cornerRadius : 0,
				RoundBottomRightCorner ? cornerRadius : 0,
				RoundBottomLeftCorner ? cornerRadius : 0);
		}

		public ManualToggleSetButton()
		{
			if ((Application.Current is Application app)
			 && app.TryFindResource(typeof(ToggleButton), app.ActualThemeVariant, out var defaultTheme))
				Theme = defaultTheme as ControlTheme;
		}

		protected override void Toggle()
		{
			// Externally-managed state; do nothing directly.
		}
	}

	class HeightRatioConverter(double ratio) : IValueConverter
	{
		public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
		{
				if (value is double height)
					return height * ratio;

				return 2;
		}

		public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
			=> throw new NotImplementedException();
	}

	[MemberNotNull(nameof(grdLayout))]
	[MemberNotNull(nameof(vbStop))]
	[MemberNotNull(nameof(vbPause))]
	[MemberNotNull(nameof(vbRecord))]
	[MemberNotNull(nameof(vbPlay))]
	[MemberNotNull(nameof(tbStop))]
	[MemberNotNull(nameof(tbPause))]
	[MemberNotNull(nameof(tbRecord))]
	[MemberNotNull(nameof(tbPlay))]
	[MemberNotNull(nameof(tbBridge))]
	[MemberNotNull(nameof(imgStop))]
	[MemberNotNull(nameof(imgPause))]
	[MemberNotNull(nameof(imgRecord))]
	[MemberNotNull(nameof(imgPlay))]
	void InitializeControl()
	{
		grdLayout = new Grid();
		vbStop = new Viewbox();
		vbPause = new Viewbox();
		vbRecord = new Viewbox();
		vbPlay = new Viewbox();
		tbStop = new ManualToggleSetButton();
		tbPause = new ManualToggleSetButton();
		tbRecord = new ManualToggleSetButton();
		tbPlay = new ManualToggleSetButton();
		tbBridge = new ManualToggleSetButton();
		imgStop = new Stop();
		imgPause = new Pause();
		imgRecord = new Record();
		imgPlay = new Play();

		var spacerConverter = new HeightRatioConverter(.2);

		Control spacer1 = new Control();
		Control spacer2 = new Control();

		spacer1.Bind(
			Control.WidthProperty,
			new Binding() { Source = this, Path = "Height", Converter = spacerConverter });
		spacer2.Bind(
			Control.WidthProperty,
			new Binding() { Source = this, Path = "Height", Converter = spacerConverter });

		Grid.SetColumn(spacer1, 1);
		Grid.SetColumn(spacer2, 3);

		// tbStop
		tbStop.Content = imgStop;
		AutomationProperties.SetName(tbStop, "Stop");
		ToolTip.SetTip(tbStop, "Stop");
		tbStop.Click += (_, _) => RaiseEvent(new RoutedEventArgs(StopClickEvent, this));

		// tbPause
		tbPause.Content = imgPause;
		AutomationProperties.SetName(tbPause, "Pause");
		ToolTip.SetTip(tbPause, "Pause");
		tbPause.Click += (_, _) => RaiseEvent(new RoutedEventArgs(PauseClickEvent, this));

		// tbRecord
		tbRecord.Content = imgRecord;
		AutomationProperties.SetName(tbRecord, "Record");
		ToolTip.SetTip(tbRecord, "Record");
		tbRecord.RoundTopRightCorner = false;
		tbRecord.RoundBottomRightCorner = false;
		tbRecord.Click += (_, _) => RaiseEvent(new RoutedEventArgs(RecordClickEvent, this));

		// tbPlay
		tbPlay.Content = imgPlay;
		AutomationProperties.SetName(tbPlay, "Play");
		ToolTip.SetTip(tbPlay, "Play");
		tbPlay.RoundTopLeftCorner = false;
		tbPlay.RoundBottomLeftCorner = false;
		tbPlay.Click += (_, _) => RaiseEvent(new RoutedEventArgs(PlayClickEvent, this));

		// The bridge has its own lower row, below the full-size icon
		// buttons. It owns the joined hit region and has no visible caption.
		AutomationProperties.SetName(tbBridge, "Play + Record");
		ToolTip.SetTip(tbBridge, "Play + Record");
		tbBridge.RoundTopLeftCorner = tbBridge.RoundTopRightCorner = false;
		tbBridge.Padding = new Thickness(0);
		tbBridge.MinHeight = tbBridge.MinWidth = 0;
		tbBridge.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		tbBridge.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
		tbBridge.Click += (_, _) => RaiseEvent(new RoutedEventArgs(BridgeClickEvent, this));
		var bridgeRegion = new Border
		{
			Child = tbBridge,
			ClipToBounds = true,
		};
		Grid.SetColumn(bridgeRegion, 4);
		Grid.SetColumnSpan(bridgeRegion, 2);
		Grid.SetRow(bridgeRegion, 2);

		// vbStop
		vbStop.Child = tbStop;
		vbStop.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
		vbStop.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		vbStop.Stretch = Avalonia.Media.Stretch.Uniform;

		Grid.SetColumn(vbStop, 0);
		Grid.SetRow(vbStop, 1);

		// vbPause
		vbPause.Child = tbPause;
		vbPause.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
		vbPause.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		vbPause.Stretch = Avalonia.Media.Stretch.Uniform;

		Grid.SetColumn(vbPause, 2);
		Grid.SetRow(vbPause, 1);

		// vbRecord
		vbRecord.Child = tbRecord;
		vbRecord.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
		vbRecord.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		vbRecord.Stretch = Avalonia.Media.Stretch.Uniform;

		Grid.SetColumn(vbRecord, 4);
		Grid.SetRow(vbRecord, 1);

		// vbPlay
		vbPlay.Child = tbPlay;
		vbPlay.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
		vbPlay.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		vbPlay.Stretch = Avalonia.Media.Stretch.Uniform;

		Grid.SetColumn(vbPlay, 5);
		Grid.SetRow(vbPlay, 1);

		// grdLayout — all four Viewboxes occupy the same full first
		// row, with their identical theme padding and icon dimensions.
		grdLayout.RowDefinitions.Add(new RowDefinition(new GridLength(.35, GridUnitType.Star)));
		grdLayout.RowDefinitions.Add(new RowDefinition(new GridLength(1, GridUnitType.Star)));
		grdLayout.RowDefinitions.Add(new RowDefinition(new GridLength(.35, GridUnitType.Star)));
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.ColumnDefinitions.Add(new ColumnDefinition() { Width = GridLength.Auto });
		grdLayout.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
		grdLayout.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
		grdLayout.Children.Add(vbStop);
		grdLayout.Children.Add(spacer1);
		grdLayout.Children.Add(vbPause);
		grdLayout.Children.Add(spacer2);
		grdLayout.Children.Add(vbRecord);
		grdLayout.Children.Add(vbPlay);
		grdLayout.Children.Add(bridgeRegion);

		// this
		this.Content = grdLayout;
		this.Height = 25;

		ActualThemeVariantChanged += (_, _) => UpdateButtonColours();;
	}

	static RecordHeadControls()
	{
		IsEnabledProperty.Changed.AddClassHandler<RecordHeadControls>(
			static (control, e) =>
			{
				control.UpdateButtonColours();
			});

		ButtonStateProperty.Changed.AddClassHandler<RecordHeadControls>(
			static (control, e) =>
			{
				control.UpdateButtonStates();
			});
	}

	void UpdateButtonColours()
	{
		if (!IsEnabled)
		{
			imgStop.Foreground = Brushes.Gray;
			imgPause.Foreground = Brushes.Gray;
			imgRecord.Foreground = Brushes.Gray;
			imgPlay.Foreground = Brushes.Gray;
		}
		else
		{
			IBrush baseColour;

			if (this.TryFindResource("SystemControlForegroundBaseHighBrush", ActualThemeVariant, out var value)
			 && (value is IBrush resourceBrush))
				baseColour = resourceBrush;
			else
				baseColour = Brushes.Blue; // Shouldn't ever happen

			bool isLight = (ActualThemeVariant == ThemeVariant.Light);

			IBrush enabledForeground = isLight ? Brushes.Black : Brushes.White;

			if (this.TryFindResource("SystemControlForegroundBaseHighBrush", this.ActualThemeVariant, out var foregroundResource)
			 && (foregroundResource is IBrush foregroundBrush))
				enabledForeground = foregroundBrush;

			imgStop.Foreground = enabledForeground;
			imgPause.Foreground = enabledForeground;

			imgRecord.Foreground = tbRecord.IsChecked is true
				? (isLight ? s_lightThemeRedActive : s_darkThemeRedActive)
				: (isLight ? s_lightThemeRed : s_darkThemeRed);

			imgPlay.Foreground = tbPlay.IsChecked is true
				? (isLight ? s_lightThemeGreenActive : s_darkThemeGreenActive)
				: (isLight ? s_lightThemeGreen : s_darkThemeGreen);
			if (!MovingEnabled)
				imgRecord.Foreground = imgPlay.Foreground = Brushes.Gray;
		}
	}

	void UpdateButtonStates()
	{
		var state = ButtonState;

		tbStop.IsChecked = (state == PatternInputMode.Stop);
		tbPause.IsChecked = (state == PatternInputMode.Pause);
		tbRecord.IsChecked = (state == PatternInputMode.Record) || (state == PatternInputMode.PlayRecord);
		tbPlay.IsChecked = state is PatternInputMode.PlayOnly or PatternInputMode.PlayRecord;
		tbBridge.IsChecked = state == PatternInputMode.PlayRecord;

		UpdateButtonColours();
	}
}
