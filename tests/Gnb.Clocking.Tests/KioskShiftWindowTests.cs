using System.Net;
using System.Text;
using Gnb.Clocking.Application.Clocking;
using Gnb.Clocking.Domain.Clocking;
using Gnb.Clocking.Infrastructure.ClockKiosk;
using Gnb.Clocking.Infrastructure.ClockKiosk.Offline;
using Xunit;

namespace Gnb.Clocking.Tests;

/// <summary>
/// The shift window from the badge lookup: it makes an open shift expire on the device clock (so an outage
/// cannot keep yesterday's shift "on"), and an older server that sends no window behaves as before.
/// </summary>
public sealed class KioskShiftWindowTests : IAsyncDisposable
{
    private const string Key = "test-kiosk-key-0123456789abcdef0123";
    private const string Rfid = "04A1C8E291";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gnb-window-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHandler _handler = new();
    private OfflineClockStore? _store;

    public async ValueTask DisposeAsync()
    {
        if (_store != null)
            await _store.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private OfflineClockStore Store()
    {
        Directory.CreateDirectory(_root);
        return _store ??= new OfflineClockStore(Path.Combine(_root, "clock-queue.db3"));
    }

    private ClockKioskApiClient Api() => new(
        new HttpClient(_handler),
        new ClockKioskApiOptions { BaseUrl = "http://clock.test", ApiKey = Key, PhotoRoot = _root });

    private static string BadgeJson(bool onShift, string openClockIn, string? extra) => $$"""
        {"user_id":1042,"employee_number":"E-042","rfid_number":"{{Rfid}}","first_name":"Maya","last_name":"Chen","rfid":"{{Rfid}}",
         "tenant_id":6,"organization_id":16,"is_on_shift":{{(onShift ? "true" : "false")}},
         "open_clock_in":{{(onShift ? $"\"{openClockIn}\"" : "null")}},"reference_date":"2026-09-22",
         "assignment":"Inbound sort","client_name":"Sysco","site":"Brampton DC","punch_card_id":500{{extra}}}
        """;

    private static RosterEntry Maya() => new()
    {
        RfidNumber = Rfid,
        UserId = 1042,
        EmployeeNumber = "E-042",
        FirstName = "Maya",
        LastName = "Chen",
        TenantId = 6,
        OrganizationId = 16,
        Assignment = "Inbound sort",
    };

    // ---- KioskShiftCache expiry -------------------------------------------------------------------

    [Fact]
    public void An_open_shift_expires_once_the_window_has_closed()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
        var cache = new KioskShiftCache(time);
        var openAt = new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero);
        var closes = new DateTimeOffset(2026, 9, 23, 5, 0, 0, TimeSpan.Zero);

        cache.SetShift(1042, openAt, closes);

        Assert.Equal(openAt, cache.GetOpenClockIn(1042));
        Assert.Equal(1, cache.OpenCount);

        // Exactly at the boundary the window is still open: expiry is strictly "now > window" at minute precision.
        time.Now = closes;
        Assert.Equal(openAt, cache.GetOpenClockIn(1042));

        time.Now = closes.AddMinutes(1);
        Assert.Null(cache.GetOpenClockIn(1042));
        Assert.Equal(0, cache.OpenCount);
        Assert.True(cache.IsWindowClosed(1042));
    }

    [Fact]
    public void The_window_is_compared_at_minute_precision_like_the_server()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 9, 23, 5, 0, 59, TimeSpan.Zero));
        var cache = new KioskShiftCache(time);
        var openAt = new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero);
        var closes = new DateTimeOffset(2026, 9, 23, 5, 0, 0, TimeSpan.Zero);
        cache.SetShift(1042, openAt, closes);

        // 05:00:59 is still the 05:00 minute: inside the window.
        Assert.Equal(openAt, cache.GetOpenClockIn(1042));
        Assert.False(cache.IsWindowClosed(1042));

        // 05:01:00 is the next minute: expired.
        time.Now = new DateTimeOffset(2026, 9, 23, 5, 1, 0, TimeSpan.Zero);
        Assert.Null(cache.GetOpenClockIn(1042));
        Assert.True(cache.IsWindowClosed(1042));
    }

    [Fact]
    public void A_window_with_seconds_and_an_offset_is_still_cut_to_the_minute()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 9, 23, 13, 0, 59, TimeSpan.FromHours(8)));
        var cache = new KioskShiftCache(time);
        var openAt = new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero);
        cache.SetShift(1042, openAt, new DateTimeOffset(2026, 9, 23, 13, 0, 30, TimeSpan.FromHours(8)));

        Assert.False(cache.IsWindowClosed(1042));

        time.Now = new DateTimeOffset(2026, 9, 23, 13, 1, 0, TimeSpan.FromHours(8));
        Assert.True(cache.IsWindowClosed(1042));
    }

    [Fact]
    public void A_shift_with_no_window_never_expires()
    {
        // An older server sends no window_closes_at: keep today's behaviour.
        var time = new FakeTime(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
        var cache = new KioskShiftCache(time);
        var openAt = new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero);

        cache.SetShift(1042, openAt);
        time.Now = openAt.AddDays(30);

        Assert.Equal(openAt, cache.GetOpenClockIn(1042));
        Assert.Equal(1, cache.OpenCount);
        Assert.Null(cache.GetWindowClosesAt(1042));
        Assert.False(cache.IsWindowClosed(1042));
    }

    [Fact]
    public void A_sessions_refresh_keeps_the_window_for_the_same_shift_only()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero));
        var cache = new KioskShiftCache(time);
        var openAt = new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero);
        var closes = new DateTimeOffset(2026, 9, 23, 5, 0, 0, TimeSpan.Zero);
        cache.SetShift(1042, openAt, closes);

        cache.Replace(
            new[] { new KeyValuePair<int, DateTimeOffset>(1042, openAt) },
            Array.Empty<ClockEvent>());
        time.Now = closes.AddMinutes(1);
        Assert.Null(cache.GetOpenClockIn(1042));

        // A different open shift is a new shift: the old window does not apply to it.
        var next = new DateTimeOffset(2026, 9, 23, 8, 0, 0, TimeSpan.Zero);
        cache.Replace(
            new[] { new KeyValuePair<int, DateTimeOffset>(1042, next) },
            Array.Empty<ClockEvent>());
        Assert.Equal(next, cache.GetOpenClockIn(1042));
    }

    [Fact]
    public void A_clock_out_keeps_the_window_so_extra_time_can_be_told_apart_offline()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 9, 22, 18, 0, 0, TimeSpan.Zero));
        var cache = new KioskShiftCache(time);
        var closes = new DateTimeOffset(2026, 9, 23, 5, 0, 0, TimeSpan.Zero);
        cache.SetShift(1042, new DateTimeOffset(2026, 9, 22, 8, 0, 0, TimeSpan.Zero), closes);

        cache.SetShift(1042, null);

        Assert.Null(cache.GetOpenClockIn(1042));
        Assert.Equal(closes, cache.GetWindowClosesAt(1042));
        Assert.False(cache.IsWindowClosed(1042));
    }

    // ---- Contracts + directory --------------------------------------------------------------------

    [Fact]
    public async Task Badge_lookup_reads_next_action_and_window()
    {
        var now = DateTimeOffset.Now;
        string closes = now.AddHours(10).ToString("o");
        _handler.On("GET", $"/api/clock-kiosk/badges/{Rfid}", HttpStatusCode.OK,
            BadgeJson(true, now.AddHours(-2).ToString("o"), $$""","next_action":"clock_out","window_closes_at":"{{closes}}" """));
        var shifts = new KioskShiftCache();
        var directory = new HttpStaffBadgeDirectory(Api(), shifts, Store());

        StaffBadge? badge = await directory.FindByRfidAsync(Rfid);

        Assert.NotNull(badge);
        Assert.Equal("clock_out", badge.NextAction);
        Assert.Equal(DateTimeOffset.Parse(closes), badge.WindowClosesAt);
        Assert.NotNull(shifts.GetOpenClockIn(1042));
        Assert.Equal(DateTimeOffset.Parse(closes), shifts.GetWindowClosesAt(1042));
    }

    [Fact]
    public async Task Badge_lookup_from_an_older_server_leaves_the_new_fields_null()
    {
        _handler.On("GET", $"/api/clock-kiosk/badges/{Rfid}", HttpStatusCode.OK,
            BadgeJson(true, DateTimeOffset.Now.AddHours(-2).ToString("o"), null));
        var shifts = new KioskShiftCache();
        var directory = new HttpStaffBadgeDirectory(Api(), shifts, Store());

        StaffBadge? badge = await directory.FindByRfidAsync(Rfid);

        Assert.NotNull(badge);
        Assert.Null(badge.NextAction);
        Assert.Null(badge.WindowClosesAt);
        Assert.NotNull(shifts.GetOpenClockIn(1042));
    }

    [Fact]
    public async Task Offline_scan_after_the_window_closed_is_a_clock_in_not_a_clock_out()
    {
        var store = Store();
        var openAt = DateTimeOffset.Now.AddHours(-30);
        await store.ReplaceRosterAsync(new[] { Maya() }, DateTimeOffset.Now);
        await store.ReplaceOpenShiftsAsync(new[] { new KeyValuePair<int, DateTimeOffset>(1042, openAt) });
        // The last online lookup said this shift's window closed an hour ago.
        _handler.On("GET", $"/api/clock-kiosk/badges/{Rfid}", HttpStatusCode.OK,
            BadgeJson(true, openAt.ToString("o"), $$""","next_action":"clock_out","window_closes_at":"{{DateTimeOffset.Now.AddHours(-1):o}}" """));
        var shifts = new KioskShiftCache();
        var directory = new HttpStaffBadgeDirectory(Api(), shifts, store);
        await directory.FindByRfidAsync(Rfid);

        _handler.FailWithNetworkError = true;
        StaffBadge? offline = await directory.FindByRfidAsync(Rfid);

        Assert.NotNull(offline);
        Assert.Null(shifts.GetOpenClockIn(1042));
        Assert.False(offline.ShiftFinished);
        Assert.Null(offline.NextAction);
    }

    [Fact]
    public async Task Offline_scan_inside_the_window_still_clocks_out()
    {
        var store = Store();
        var openAt = DateTimeOffset.Now.AddHours(-3);
        await store.ReplaceRosterAsync(new[] { Maya() }, DateTimeOffset.Now);
        await store.ReplaceOpenShiftsAsync(new[] { new KeyValuePair<int, DateTimeOffset>(1042, openAt) });
        _handler.On("GET", $"/api/clock-kiosk/badges/{Rfid}", HttpStatusCode.OK,
            BadgeJson(true, openAt.ToString("o"), $$""","next_action":"clock_out","window_closes_at":"{{DateTimeOffset.Now.AddHours(10):o}}" """));
        var shifts = new KioskShiftCache();
        var directory = new HttpStaffBadgeDirectory(Api(), shifts, store);
        await directory.FindByRfidAsync(Rfid);

        _handler.FailWithNetworkError = true;
        StaffBadge? offline = await directory.FindByRfidAsync(Rfid);

        Assert.NotNull(offline);
        Assert.Equal(openAt.ToUnixTimeSeconds(), shifts.GetOpenClockIn(1042)?.ToUnixTimeSeconds());
        Assert.False(offline.ShiftFinished);
        Assert.NotNull(offline.WindowClosesAt);
    }

    [Fact]
    public async Task Offline_scan_after_a_clock_out_taken_here_is_extra_time_inside_the_window_and_a_clock_in_after_it()
    {
        var store = Store();
        var openAt = DateTimeOffset.Now.AddHours(-9);
        await store.ReplaceRosterAsync(new[] { Maya() }, DateTimeOffset.Now);
        await store.ReplaceOpenShiftsAsync(new[] { new KeyValuePair<int, DateTimeOffset>(1042, openAt) });
        _handler.On("GET", $"/api/clock-kiosk/badges/{Rfid}", HttpStatusCode.OK,
            BadgeJson(true, openAt.ToString("o"), $$""","next_action":"clock_out","window_closes_at":"{{DateTimeOffset.Now.AddHours(8):o}}" """));
        var shifts = new KioskShiftCache();
        var directory = new HttpStaffBadgeDirectory(Api(), shifts, store);
        await directory.FindByRfidAsync(Rfid);
        // Clocked out on this device; the punch is still queued.
        await store.EnqueueAsync(new QueuedPunch
        {
            ClientPunchId = "out-1",
            UserId = 1042,
            RfidNumber = Rfid,
            UserName = "Maya Chen",
            IsClockOut = true,
            LocalTime = DateTimeOffset.Now.AddMinutes(-5),
            CapturedAt = DateTimeOffset.Now.AddMinutes(-5),
        });
        _handler.FailWithNetworkError = true;

        StaffBadge? inside = await directory.FindByRfidAsync(Rfid);
        Assert.NotNull(inside);
        Assert.True(inside.ShiftFinished);

        // Same person, window already closed: a new day's clock-in.
        shifts.SetShift(1042, null, DateTimeOffset.Now.AddMinutes(-1));
        StaffBadge? after = await directory.FindByRfidAsync(Rfid);
        Assert.NotNull(after);
        Assert.False(after.ShiftFinished);
    }

    [Fact]
    public async Task Clock_response_reads_the_rolled_over_fields_and_tolerates_their_absence()
    {
        var store = Store();
        string photo = Path.Combine(_root, "in.jpg");
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(photo, new byte[] { 0xFF, 0xD8, 0xFF });
        _handler.On("POST", "/api/clock-kiosk/clock-in", HttpStatusCode.OK, """
            {"action":"clock_in","user_id":1042,"record_id":90,"utc_time":"2026-09-23T12:00:00Z","is_extra":false,
             "extra_hint":"  Close to your next shift.  ","rolled_over_record_id":77,"rolled_over_reference_date":"2026-09-22"}
            """);
        _handler.On("GET", "/api/clock-kiosk/roster", HttpStatusCode.OK,
            "{\"users\":[],\"server_time\":\"2026-09-23T12:00:00Z\",\"count\":0}");
        _handler.On("GET", "/api/clock-kiosk/sessions", HttpStatusCode.OK, "{\"events\":[],\"open_shifts\":[],\"open_count\":0}");
        var service = new HttpClockingService(Api(), new KioskShiftCache(), new ClockKioskApiOptions
        {
            BaseUrl = "http://clock.test",
            ApiKey = Key,
            PhotoRoot = _root,
        }, store, new ClockSyncWorker(Api(), store));
        var staff = new StaffBadge(1042, "E-042", "Maya", "Chen", Rfid, "Staff", "Inbound sort", "Sysco", "Brampton DC", 6, 16, Rfid);
        var clockPhoto = new ClockPhoto("Records/2026-09-23/ClockIN.jpeg", photo, OnServer: true);

        ClockEvent saved = await service.ClockInAsync(staff, clockPhoto);

        Assert.Equal("Close to your next shift.", saved.ExtraHint);
        Assert.Equal("2026-09-22", saved.RolledOverReferenceDate);

        _handler.On("POST", "/api/clock-kiosk/clock-in", HttpStatusCode.OK,
            "{\"action\":\"clock_in\",\"user_id\":1042,\"record_id\":91,\"utc_time\":\"2026-09-23T13:00:00Z\"}");
        ClockEvent plain = await service.ClockInAsync(staff, clockPhoto);

        Assert.Null(plain.ExtraHint);
        Assert.Null(plain.RolledOverReferenceDate);
    }

    // ---- Wording ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("clock_in", "Clock in")]
    [InlineData("clock_out", "Clock out")]
    [InlineData("extra_in", "Extra time")]
    [InlineData("extra_out", "End extra time")]
    [InlineData("CLOCK_OUT", "Clock out")]
    [InlineData("something_new", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Action_title_follows_next_action_and_falls_back_when_missing(string? nextAction, string? expected) =>
        Assert.Equal(expected, KioskActionText.ActionTitle(nextAction));

    [Fact]
    public void Note_names_the_unclosed_shift_and_the_extra_hint()
    {
        ClockEvent saved = new(
            1042, "Maya Chen", "MC", ClockAction.In, DateTimeOffset.Now, "Inbound sort", null,
            ExtraHint: "Your extra time starts close to your next shift.",
            RolledOverReferenceDate: "2026-09-22");

        Assert.Equal(
            "Your shift on Sep 22 had no clock-out. Your supervisor will review it. Your extra time starts close to your next shift.",
            KioskActionText.Note(saved));
    }

    [Fact]
    public void Note_is_empty_when_the_server_sent_nothing_extra()
    {
        ClockEvent saved = new(1042, "Maya Chen", "MC", ClockAction.In, DateTimeOffset.Now, "Inbound sort", null);

        Assert.Equal(string.Empty, KioskActionText.Note(saved));
    }

    private sealed class FakeTime : TimeProvider
    {
        public FakeTime(DateTimeOffset now) => Now = now;

        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _routes = new();

        public bool FailWithNetworkError { get; set; }

        public void On(string method, string path, HttpStatusCode status, string body) =>
            _routes[$"{method} {path}"] = (status, body);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailWithNetworkError)
                throw new HttpRequestException("no route to host");

            if (!_routes.TryGetValue($"{request.Method.Method} {request.RequestUri!.AbsolutePath}", out var route))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(new HttpResponseMessage(route.Status)
            {
                Content = new StringContent(route.Body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
