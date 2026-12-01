using System.Drawing.Text;
using System.Management;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace CpuT;

// 화면 오른쪽 위에 항상 떠 있는 배경 투명 오버레이. 클릭은 뒤 창으로 통과하고, 종료는 트레이 아이콘 오른쪽 클릭.
// 온도가 높아지면 Windows "최대 프로세서 주파수"를 조금씩 낮춰 CPU 발열을 줄인다(쿨러 고장 대응).
public class MainForm : Form
{
    private const int ScreenMargin = 10;

    private const int EmergencyTemp = 95;    // 이 온도 이상이면 최대 프로세서 상태를 EmergencyLimit로 급감속 (100°C에서 노트북이 꺼짐)
    private const int LimitStartTemp = 85;   // 이 온도 이상이면 1초마다 최고 속도를 LimitStepMHz씩 낮춤
    private const int LimitReleaseTemp = 80; // 이 온도 이하면 1초마다 LimitStepMHz씩 다시 올림 (급감속도 해제) → 80~85°C에서 버틸 수 있는 최고 속도를 찾아감
    private const int LimitStepMHz = 200;
    private const int MinFreqMHz = 1200;
    private const int EmergencyLimit = 30;   // 급감속 시 최대 프로세서 상태(%) - 확실하게 속도를 떨어뜨림

    private const int BatteryIntervalSec = 3; // 배터리 정보는 조회 비용이 커서 몇 초에 한 번만 읽음
    private const int MaxLimit = 100;            // 평소 최대 프로세서 상태 (100 미만이면 부스트가 꺼짐)
    // 트레이 메뉴에서 고르는 모드별 최고 속도. 앱을 켜면 항상 "자동"으로 시작
    private const int EcoMaxFreqMHz = 2000;      // 절전: 가벼운 작업·유휴 때 온도를 더 낮춤
    private const int DefaultMaxFreqMHz = 3000;  // 기본: 4.9GHz 순간 부스트로 온도가 튀는 것 방지
    private const int BoostMaxFreqMHz = 3500;    // 부스트
    private const int AutoMode = -1;             // 자동: 식어 있으면 부스트, 따뜻해지면 미리 기본으로
    private const int AutoBoostTemp = 72;        // 자동 모드에서 이 온도 이하면 부스트 상한 허용
    private const int AutoDefaultTemp = 75;      // 자동 모드에서 이 온도 이상이면 기본 상한으로 (72~75°C는 유지해 오락가락 방지)

    private readonly Computer _computer = new() { IsCpuEnabled = true };
    private readonly OutlinedLabel _packageTemp = new() { AutoSize = true, Font = new Font("Segoe UI", 22, FontStyle.Bold), ForeColor = Color.White };
    private readonly OutlinedLabel _powerInfo = new() { AutoSize = true, Font = new Font("Segoe UI", 10, FontStyle.Bold), ForeColor = Color.White };
    private readonly ManagementObjectSearcher _batterySearcher = new(@"root\wmi", "SELECT PowerOnline, Charging, ChargeRate, DischargeRate FROM BatteryStatus");
    private readonly OutlinedLabel _limitInfo = new() { AutoSize = true, Font = new Font("Segoe UI", 9, FontStyle.Bold), ForeColor = Color.Orange, Visible = false };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly NotifyIcon _tray = new() { Text = "CPU 온도", Visible = true };
    private string? _trayText;
    private string _batteryText = "";
    private IHardware? _cpu;
    private ISensor? _packageSensor;
    private ISensor? _powerSensor;
    private ISensor[] _clockSensors = [];
    private float? _temp;
    private string _tempText = "";
    private string _powerText = "";
    private int _tick;
    private int _modeMHz = AutoMode;         // 선택한 모드의 최고 속도 (AutoMode면 온도에 따라 결정)
    private bool _autoBoost;                 // 자동 모드에서 지금 부스트 상한을 허용 중인지
    private bool _emergency;
    private int _capMHz = DefaultMaxFreqMHz; // 지금 걸려 있는 최고 속도 (온도 때문에 TopFreqMHz보다 낮아질 수 있음)
    private bool _moveMode;                  // 트레이 메뉴 "위치 이동" 중: 클릭 통과를 끄고 끌어서 옮길 수 있음
    private Point? _savedLocation = LoadPosition(); // 사용자가 옮긴 위치. 없으면 오른쪽 위

    // 옮긴 위치는 재부팅해도 유지되도록 파일에 저장
    private static readonly string PositionPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CpuT", "position.txt");
    private bool _overlayVisible;            // 사용자가 메뉴에서 고른 표시 여부. 앱을 켜면 항상 숨긴 상태로 시작 (온도 감시·보호는 계속 동작)
    private bool _hotAlert;                  // 85°C 이상이라 숨겨 둔 오버레이를 잠시 띄운 상태 (80°C 이하로 식으면 해제)
    // 이 파일이 있으면 85°C 이상이어도 오버레이를 자동으로 띄우지 않음 (과열 보호는 그대로 동작)
    private static readonly string NoHotPopupPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CpuT", "no-hot-popup");
    private bool _hotPopup = !File.Exists(NoHotPopupPath);

    private int TopFreqMHz => _modeMHz != AutoMode ? _modeMHz : _autoBoost ? BoostMaxFreqMHz : DefaultMaxFreqMHz;

    public MainForm()
    {
        Text = "CPU 온도";
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        TransparencyKey = Color.Black; // 검은 배경 부분을 완전히 투명하게
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(8);

        var menu = new ContextMenuStrip();
        // 모드 3개 중 하나만 체크되는 메뉴
        var modeItems = new[]
        {
            new ToolStripMenuItem($"자동 ({DefaultMaxFreqMHz / 1000.0:0.0}~{BoostMaxFreqMHz / 1000.0:0.0}GHz)") { Tag = AutoMode, Checked = true },
            new ToolStripMenuItem($"절전 (최대 {EcoMaxFreqMHz / 1000.0:0.0}GHz)") { Tag = EcoMaxFreqMHz },
            new ToolStripMenuItem($"기본 (최대 {DefaultMaxFreqMHz / 1000.0:0.0}GHz)") { Tag = DefaultMaxFreqMHz },
            new ToolStripMenuItem($"부스트 (최대 {BoostMaxFreqMHz / 1000.0:0.0}GHz)") { Tag = BoostMaxFreqMHz },
        };
        foreach (var item in modeItems)
        {
            item.Click += (_, _) =>
            {
                foreach (var other in modeItems)
                    other.Checked = other == item;
                SetMode((int)item.Tag!);
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        var overlayItem = new ToolStripMenuItem("오버레이 표시") { CheckOnClick = true, Checked = _overlayVisible };
        overlayItem.CheckedChanged += (_, _) => SetOverlayVisible(overlayItem.Checked);
        menu.Items.Add(overlayItem);
        var hotPopupItem = new ToolStripMenuItem("85°C 넘으면 자동 표시") { CheckOnClick = true, Checked = _hotPopup };
        hotPopupItem.CheckedChanged += (_, _) => SetHotPopup(hotPopupItem.Checked);
        menu.Items.Add(hotPopupItem);
        var moveItem = new ToolStripMenuItem("위치 이동") { CheckOnClick = true };
        moveItem.CheckedChanged += (_, _) => SetMoveMode(moveItem.Checked);
        menu.Items.Add(moveItem);
        menu.Items.Add("종료", null, (_, _) => Close());
        _tray.ContextMenuStrip = menu;
        UpdateTrayIcon("--", Color.Gray);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        layout.Controls.Add(_packageTemp);
        layout.Controls.Add(_powerInfo);
        layout.Controls.Add(_limitInfo);
        Controls.Add(layout);
        foreach (Control c in new Control[] { this, layout, _packageTemp, _powerInfo, _limitInfo })
            c.MouseDown += StartDrag;
        _ = Handle; // 오버레이를 숨긴 채 시작해도 창이 만들어져 있어야 종료(Close)·정리가 정상 동작함

        if (!PawnIo.IsInstalled)
        {
            _tempText = "CPU --°C";
            _powerText = "PawnIO 드라이버 필요\nhttps://pawnio.eu";
            return;
        }

        _computer.Open();
        SetMaxFrequency(DefaultMaxFreqMHz); // 기본 속도에서 시작 (자동 모드는 식어 있으면 1초에 0.2GHz씩 부스트까지 올라감)
        SetMaxProcessorState(MaxLimit);     // 이전 실행이 비정상 종료돼 남은 온도 제한 초기화
        _timer.Tick += (_, _) => UpdateTemperatures();
        _timer.Start();
        UpdateTemperatures();
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x80000;
    private const int WS_EX_TRANSPARENT = 0x20;   // 마우스 클릭이 이 창을 통과해 뒤 창으로 간다
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED;
            if (!_moveMode)
                cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    // 오버레이를 숨겨도 앱(온도 감시·과열 보호·트레이 아이콘)은 계속 동작한다
    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(value && (_overlayVisible || _hotAlert));

    private void SetOverlayVisible(bool on)
    {
        _overlayVisible = on;
        Visible = on || _hotAlert;
    }

    private void SetHotPopup(bool on)
    {
        _hotPopup = on;
        if (on)
        {
            File.Delete(NoHotPopupPath);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NoHotPopupPath)!);
            File.WriteAllText(NoHotPopupPath, "");
            _hotAlert = false; // 지금 과열로 떠 있던 오버레이도 바로 숨김
            Visible = _overlayVisible;
        }
    }

    // 위치 이동 중에는 배경을 회색으로 보이게 하고 클릭 통과를 꺼서 끌 수 있게 한다
    private void SetMoveMode(bool on)
    {
        _moveMode = on;
        BackColor = on ? Color.FromArgb(70, 70, 70) : Color.Black;
        Cursor = on ? Cursors.SizeAll : Cursors.Default;
        int ex = GetWindowLong(Handle, GWL_EXSTYLE);
        SetWindowLong(Handle, GWL_EXSTYLE, on ? ex & ~WS_EX_TRANSPARENT : ex | WS_EX_TRANSPARENT);
    }

    // 테두리 없는 창을 제목 표시줄처럼 끌게 하는 방법. SendMessage는 끌기가 끝나야 돌아온다.
    private void StartDrag(object? sender, MouseEventArgs e)
    {
        if (!_moveMode || e.Button != MouseButtons.Left)
            return;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
        _savedLocation = Location;
        Directory.CreateDirectory(Path.GetDirectoryName(PositionPath)!);
        File.WriteAllText(PositionPath, $"{Location.X},{Location.Y}");
    }

    private static Point? LoadPosition()
    {
        if (!File.Exists(PositionPath))
            return null;
        var parts = File.ReadAllText(PositionPath).Split(',');
        return parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y) ? new Point(x, y) : null;
    }

    // 크기가 바뀔 때마다(글자 길이 변화 등) 저장된 위치(없으면 오른쪽 위)에 다시 놓되, 화면 밖으로 나가지 않게 한다.
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_savedLocation is not Point p)
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            Location = new Point(area.Right - Width - ScreenMargin, area.Top + ScreenMargin);
            return;
        }
        var wa = Screen.FromPoint(p).WorkingArea;
        Location = new Point(Math.Clamp(p.X, wa.Left, wa.Right - Width), Math.Clamp(p.Y, wa.Top, wa.Bottom - Height));
    }

    // 쓰는 센서는 처음 한 번만 찾아 두고 매초 다시 찾지 않는다 (CPU 센서 목록은 실행 중에 바뀌지 않음)
    private bool FindSensors()
    {
        _cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (_cpu == null)
            return false;
        _cpu.Update();
        // "Distance to TjMax" 센서는 온도가 아니라 한계까지 남은 값이라 제외
        var temps = _cpu.Sensors.Where(s => s.SensorType == SensorType.Temperature && !s.Name.Contains("Distance")).ToList();
        _packageSensor = temps.FirstOrDefault(s => s.Name.Contains("Package")) ?? temps.FirstOrDefault();
        _powerSensor = _cpu.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power && s.Name == "CPU Package");
        // Bus Speed는 코어 속도가 아니라 제외
        _clockSensors = _cpu.Sensors.Where(s => s.SensorType == SensorType.Clock && !s.Name.Contains("Bus")).ToArray();
        return true;
    }

    private void UpdateTemperatures()
    {
        if (_cpu == null && !FindSensors())
        {
            _tempText = "CPU 없음";
            if (Visible)
                ApplyLabels();
            return;
        }

        _cpu!.Update();

        _temp = _packageSensor?.Value;
        _tempText = _temp is float t ? $"CPU {t:0}°C" : "CPU N/A";

        if (_tick++ % BatteryIntervalSec == 0)
            _batteryText = BatteryText();
        _powerText = $"CPU {(_powerSensor?.Value is float w ? $"{w:0}W" : "--")} · {_batteryText}";

        string tip = $"{_tempText}\n{_powerText}";
        if (_tray.Text != tip)
            _tray.Text = tip;
        UpdateTrayIcon(_temp is float t2 ? $"{t2:0}" : "--", _temp is float t3 ? TempColor(t3) : Color.Gray);

        if (_temp is float temp)
        {
            AdjustLimit(temp, MaxCoreClockMHz());

            // 오버레이를 숨겨 뒀어도 85°C 이상이면 자동으로 띄우고, 80°C 이하로 식으면 다시 숨긴다
            bool hot = _hotPopup && (temp >= LimitStartTemp || (_hotAlert && temp > LimitReleaseTemp));
            if (hot != _hotAlert)
            {
                _hotAlert = hot;
                Visible = _overlayVisible || _hotAlert;
            }
        }

        // 오버레이가 숨겨져 있으면 글자·레이아웃 계산을 건너뛴다 (다시 보일 때 OnVisibleChanged에서 반영)
        if (Visible)
            ApplyLabels();
    }

    private void ApplyLabels()
    {
        _packageTemp.Text = _tempText;
        _packageTemp.ForeColor = TempColor(_temp);
        _powerInfo.Text = _powerText;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
            ApplyLabels();
    }

    // 가장 빠른 코어의 현재 속도(MHz)
    private float? MaxCoreClockMHz()
    {
        float? max = null;
        foreach (var s in _clockSensors)
            if (s.Value is float v && (max == null || v > max))
                max = v;
        return max;
    }

    // 충전/방전 전력은 Windows 배터리 정보(root\wmi BatteryStatus, mW 단위)에서 읽는다
    private string BatteryText()
    {
        using var results = _batterySearcher.Get();
        foreach (ManagementObject b in results)
        {
            using (b)
            {
                if (Convert.ToBoolean(b["Charging"]))
                    return $"충전 {Convert.ToDouble(b["ChargeRate"]) / 1000:0}W";
                if (Convert.ToBoolean(b["PowerOnline"]))
                    return "충전 안 함";
                return $"배터리 {Convert.ToDouble(b["DischargeRate"]) / 1000:0}W\n{RemainingTimeText()}";
            }
        }
        return "배터리 없음";
    }

    // Windows가 계산한 남은 사용 시간(사용량 변화를 평균 낸 값). 막 충전기를 뽑았을 때는 아직 모름(-1).
    private static string RemainingTimeText()
    {
        int sec = System.Windows.Forms.SystemInformation.PowerStatus.BatteryLifeRemaining;
        if (sec < 0)
            return "남은 시간 계산 중";
        var t = TimeSpan.FromSeconds(sec);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}시간 {t.Minutes}분 남음" : $"{t.Minutes}분 남음";
    }

    private static Color TempColor(float? temp) => temp switch
    {
        >= 85 => Color.Red,
        >= 70 => Color.Orange,
        _ => Color.LightGreen,
    };

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    // 트레이 아이콘을 "온도 숫자 + 색 배경" 그림으로 바꾼다. 숫자가 바뀔 때만 다시 그림.
    private void UpdateTrayIcon(string text, Color back)
    {
        if (text == _trayText)
            return;
        _trayText = text;

        int size = System.Windows.Forms.SystemInformation.SmallIconSize.Width;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font("Segoe UI", size * (text.Length >= 3 ? 0.5f : 0.72f), FontStyle.Bold, GraphicsUnit.Pixel))
        // GenericTypographic: 기본 여백을 없애야 16px 아이콘에 두세 자리 숫자가 줄바꿈 없이 들어감
        using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
        {
            format.Alignment = StringAlignment.Center;
            format.LineAlignment = StringAlignment.Center;
            format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            g.Clear(back);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(text, font, Brushes.Black, new RectangleF(0, 0, size, size), format);
        }

        var old = _tray.Icon;
        _tray.Icon = Icon.FromHandle(bmp.GetHicon());
        if (old != null)
            DestroyIcon(old.Handle); // GetHicon으로 만든 핸들은 직접 해제해야 누수가 없음
    }

    // 85°C 이상이면 최고 속도를 200MHz씩 낮추고 75°C 이하면 다시 올린다 → 75~85°C에서 버틸 수 있는 가장 높은 속도에 머묾.
    // 95°C 이상은 순간적으로 치솟는 상황이라 최대 프로세서 상태를 확 낮춰 급감속한다.
    private void AdjustLimit(float temp, float? clockMHz)
    {
        bool changed = false;
        if (temp >= EmergencyTemp && !_emergency)
        {
            _emergency = true;
            SetMaxProcessorState(EmergencyLimit);
            changed = true;
        }
        else if (_emergency && temp <= LimitReleaseTemp)
        {
            _emergency = false;
            SetMaxProcessorState(MaxLimit);
            changed = true;
        }

        // 자동 모드: 72°C 이하면 부스트 상한 허용, 75°C 이상이면 기본 상한으로 미리 낮춤
        if (_modeMHz == AutoMode)
        {
            bool autoBoost = temp <= AutoBoostTemp || (_autoBoost && temp < AutoDefaultTemp);
            if (autoBoost != _autoBoost)
            {
                _autoBoost = autoBoost;
                changed = true;
            }
        }

        // 제한이 실제 속도보다 한참 높으면(전력 제한 등으로 이미 느린 경우) 낮춰도 효과가 없으므로 실제 속도 바로 아래부터 낮춘다
        int from = clockMHz is float c && c < _capMHz - 2 * LimitStepMHz ? (int)c / 100 * 100 : _capMHz;
        int next = temp >= LimitStartTemp ? Math.Max(MinFreqMHz, from - LimitStepMHz)
                 : temp <= LimitReleaseTemp ? Math.Min(TopFreqMHz, _capMHz + LimitStepMHz)
                 : _capMHz;
        next = Math.Min(next, TopFreqMHz); // 자동 모드에서 상한이 내려가면 바로 따라 내려감
        if (next != _capMHz)
        {
            _capMHz = next;
            SetMaxFrequency(_capMHz);
            changed = true;
        }

        if (changed)
            UpdateLimitInfo();
    }

    // 트레이 메뉴 모드 선택: 최고 속도 상한만 바꾼다. 온도 때문에 제한 중이면 그 제한은 유지하고, 풀릴 때 새 상한까지 올라간다.
    private void SetMode(int modeMHz)
    {
        bool throttled = _capMHz < TopFreqMHz;
        _modeMHz = modeMHz;
        if (!throttled || _capMHz > TopFreqMHz)
        {
            _capMHz = TopFreqMHz;
            SetMaxFrequency(_capMHz);
        }
        UpdateLimitInfo();
    }

    private void UpdateLimitInfo()
    {
        _limitInfo.Text = _emergency ? "과열! CPU 속도 급감속 중"
                        : _capMHz < TopFreqMHz ? $"CPU 속도 제한 {_capMHz / 1000.0:0.0}GHz"
                        : _modeMHz == BoostMaxFreqMHz ? $"부스트 켜짐 (최대 {BoostMaxFreqMHz / 1000.0:0.0}GHz)"
                        : _modeMHz == EcoMaxFreqMHz ? $"절전 모드 (최대 {EcoMaxFreqMHz / 1000.0:0.0}GHz)"
                        : "";
        _limitInfo.Visible = _limitInfo.Text != "";
    }

    // Windows 전원 설정 GUID (powercfg의 SUB_PROCESSOR / PROCFREQMAX / PROCTHROTTLEMAX)
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static readonly Guid ProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);
    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);
    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);
    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    // "최대 프로세서 주파수"(MHz, 0 = 제한 없음)를 충전기/배터리 양쪽에 설정하고 즉시 적용
    private static void SetMaxFrequency(int mhz) => WriteProcessorSetting(ProcFreqMax, mhz);

    // 충전기/배터리 양쪽의 "최대 프로세서 상태"를 바꾸고 즉시 적용
    private static void SetMaxProcessorState(int percent) => WriteProcessorSetting(ProcThrottleMax, percent);

    // 외부 프로그램(powercfg)을 띄우지 않고 Windows 전원 API를 직접 호출한다.
    // (빠르고, 실행 폴더에 심어 둔 가짜 powercfg.exe가 관리자 권한으로 실행될 위험도 없음)
    private static void WriteProcessorSetting(Guid setting, int value)
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemePtr) != 0)
            return;
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            var sub = SubProcessor;
            PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value);
            PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value);
            PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        }
        finally
        {
            LocalFree(schemePtr);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        if (_capMHz != DefaultMaxFreqMHz)
            SetMaxFrequency(DefaultMaxFreqMHz); // 앱을 끄면 모드·온도 제한은 풀고 기본 속도로 (쿨러 고장 대비)
        if (_emergency)
            SetMaxProcessorState(MaxLimit);
        _computer.Close();
        _batterySearcher.Dispose();
        _tray.Dispose(); // 안 하면 종료 후에도 트레이에 아이콘이 남아 보임
        base.OnFormClosed(e);
    }
}
