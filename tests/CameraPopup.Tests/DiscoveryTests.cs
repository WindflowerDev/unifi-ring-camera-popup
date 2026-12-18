using CameraPopup;
using FakeHomeAssistant;

namespace CameraPopup.Tests;

public class DiscoveryTests : IAsyncLifetime
{
    static int nextPort = 28123;
    FakeHa fake = null!;
    HaSnapshot ha = null!;
    Uri web = null!;

    public async Task InitializeAsync()
    {
        int port = Interlocked.Increment(ref nextPort);
        fake = new FakeHa(port);
        fake.Start();
        web = new Uri("http://127.0.0.1:" + port);
        await using HaConnection c = await HaConnection.Open(web, FakeHa.TestToken, CancellationToken.None);
        ha = await HaSnapshot.Read(c, CancellationToken.None);
    }

    public Task DisposeAsync() { fake.Dispose(); return Task.CompletedTask; }

    [Fact]
    public void Doorbell_entries_become_one_camera_and_entries_without_video_are_hidden()
    {
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), null);
        FoundCamera porch = Assert.Single(f, x => x.Name == "Porch");
        Assert.Equal("camera.porch_live_view", porch.Key);
        Assert.Contains("camera.porch", porch.Merged);
        Assert.Contains("camera.porch_snapshot", porch.Merged);
        Assert.Equal("camera.porch", porch.PictureEntity);   // a still from its own device, so the doorbell isn't woken
        Assert.DoesNotContain(f, x => x.Key == "camera.porch" || x.Key == "camera.porch_snapshot");
    }

    [Fact]
    public void Channels_of_one_camera_are_combined_and_the_sharpest_is_kept()
    {
        FoundCamera d = Assert.Single(Discovery.Find(ha, new AppSettings(), null), x => x.Name == "Driveway");
        Assert.Equal("camera.driveway_high_resolution_channel", d.Key);
        Assert.Contains("camera.driveway_medium_resolution_channel", d.Merged);
    }

    [Fact]
    public void Sensors_come_from_the_cameras_own_device()
    {
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), null);
        FoundCamera porch = f.Single(x => x.Name == "Porch");
        Assert.Equal(new[] { "event.porch_motion" }, porch.Motion);
        Assert.Equal(new[] { "event.porch_ding" }, porch.Doorbell);
        Assert.False(porch.SensorsFromNamesake);
        FoundCamera d = f.Single(x => x.Name == "Driveway");
        Assert.Equal(new[] { "binary_sensor.driveway_motion" }, d.Motion);   // person detection is left out
        Assert.Empty(d.Doorbell);
    }

    [Theory]
    [InlineData("binary_sensor.porch_ding", true)]
    [InlineData("binary_sensor.porch_ding_2", true)]
    [InlineData("binary_sensor.front_doorbell", true)]
    [InlineData("binary_sensor.porch_doorbell_ringing", true)]
    [InlineData("binary_sensor.porch_button_pressed", true)]
    [InlineData("binary_sensor.landing_motion", false)]
    [InlineData("binary_sensor.building_is_dark", false)]
    [InlineData("binary_sensor.doorbell_motion", false)]
    [InlineData("binary_sensor.doorbell_motion_2", false)]
    [InlineData("binary_sensor.doorbell_is_dark", false)]
    [InlineData("binary_sensor.doorbell_animal_detected", false)]
    public void Only_a_doorbell_press_counts_as_a_doorbell(string entity, bool press) =>
        Assert.Equal(press, AppSettings.LooksLikeDoorbell(entity));

    [Fact]
    public void A_sensor_labelled_motion_is_never_a_doorbell()
    {
        ha.Entities.Add(new HaEntity { EntityId = "binary_sensor.garden_doorbell", Name = "Garden doorbell", DeviceClass = "motion", DeviceId = "dev-garden" });
        FoundCamera g = Discovery.Find(ha, new AppSettings(), null).Single(x => x.Key == "camera.garden_high_resolution_channel");
        Assert.Contains("binary_sensor.garden_doorbell", g.Motion);
        Assert.Empty(g.Doorbell);
    }

    [Fact]
    public void Person_and_vehicle_detections_are_found_but_off_until_chosen()
    {
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), null);
        FoundCamera d = f.Single(x => x.Name == "Driveway");
        Assert.Equal(new[] { "binary_sensor.driveway_person_detected" }, d.People);
        Assert.Equal(new[] { "binary_sensor.driveway_vehicle_detected" }, d.Vehicles);
        Assert.Empty(f.Single(x => x.Name == "Porch").People);   // Ring has none

        AppSettings s = new();
        Discovery.Apply(s, f, new List<string> { d.Key }, new Dictionary<string, (int, int)>());
        CameraSettings c = s.Cameras.Single();
        Assert.Equal(Detect.AnyMotion, c.Detect);
        Assert.Equal(new[] { "binary_sensor.driveway_motion" }, c.MotionTriggers());
        c.Detect = Detect.People;
        Assert.Equal(new[] { "binary_sensor.driveway_person_detected" }, c.MotionTriggers());
        c.Detect = Detect.PeopleOrVehicles;
        Assert.Equal(new[] { "binary_sensor.driveway_person_detected", "binary_sensor.driveway_vehicle_detected" }, c.MotionTriggers());

        // sensors gone from Home Assistant: back to any motion rather than never popping up
        c.People.Clear(); c.Vehicles.Clear();
        Assert.Equal(new[] { "binary_sensor.driveway_motion" }, c.MotionTriggers());

        // a camera set up before this version picks them up again
        Assert.True(Discovery.UpdateDetections(c, ha));
        Assert.Equal(new[] { "binary_sensor.driveway_vehicle_detected" }, c.Vehicles);
        Assert.False(Discovery.UpdateDetections(c, ha));
    }

    [Fact]
    public void Same_name_from_another_integration_is_a_question_for_the_user()
    {
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), null);
        List<FoundCamera> gardens = f.Where(x => x.Name == "Garden").ToList();
        Assert.Equal(2, gardens.Count);
        Assert.Single(gardens, g => g.MaybeSameAs != null);
    }

    [Fact]
    public void The_users_answer_about_two_cameras_is_followed()
    {
        string a = "camera.garden_high_resolution_channel", b = "camera.garden";
        AppSettings same = new() { Same = { new() { a, b } } };
        Assert.Single(Discovery.Find(ha, same, null), x => x.Name == "Garden");
        AppSettings different = new() { NotSame = { new() { a, b } } };
        List<FoundCamera> g = Discovery.Find(ha, different, null).Where(x => x.Name == "Garden").ToList();
        Assert.Equal(2, g.Count);
        Assert.All(g, x => Assert.Null(x.MaybeSameAs));
    }

    [Fact]
    public void Doors_are_suggested_and_the_car_is_never_offered()
    {
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), null);
        Assert.Equal("lock.front_door_lock", f.Single(x => x.Name == "Porch").Suggestion?.Entity);
        Assert.Equal("cover.garage_door", f.Single(x => x.Name == "Driveway").Suggestion?.Entity);
        Assert.All(f, x => Assert.DoesNotContain("family_car", x.Suggestion?.Entity ?? ""));
    }

    [Fact]
    public void Suggested_buttons_stay_off_until_confirmed()
    {
        AppSettings s = new();
        List<FoundCamera> f = Discovery.Find(ha, s, null);
        Discovery.Apply(s, f, f.Select(x => x.Key), new());
        CameraSettings porch = s.Cameras.Single(c => c.Name == "Porch");
        Assert.NotNull(porch.Button);
        Assert.False(porch.Button!.Enabled);
        Assert.False(porch.Button.Confirmed);
        Assert.Equal("lock.unlock", porch.Button.Service);
        Assert.Equal(ShowWhen.Both, porch.ShowWhen);
        Assert.Empty(fake.ServiceCalls);
    }

    [Fact]
    public void UniFi_cameras_match_by_network_address_then_by_name()
    {
        List<UniFiCamera> unifi = new()
        {
            new UniFiCamera { Id = "u1", Name = "Some other name", Mac = "A0B1C2D3E402", Streams = { ["medium"] = "rtsps://example.invalid:7441/x" } },
            new UniFiCamera { Id = "u2", Name = "Garden", Mac = "" },
        };
        List<FoundCamera> f = Discovery.Find(ha, new AppSettings(), unifi);
        FoundCamera d = f.Single(x => x.Name == "Driveway");
        Assert.Equal("u1", d.UniFi?.Id);
        Assert.False(d.UniFiByName);
        FoundCamera g = f.First(x => x.Key == "camera.garden_high_resolution_channel");
        Assert.Equal("u2", g.UniFi?.Id);
        Assert.True(g.UniFiByName);
    }

    [Fact]
    public void Cameras_from_version_1_1_are_linked_without_changing_what_the_user_set()
    {
        string old = """
        { "homeAssistant": "ws://192.0.2.10:8123/api/websocket", "seconds": 30,
          "cameras": [ { "name": "Porch", "stream": "rtsp://192.0.2.10:8554/porch",
                         "triggers": ["binary_sensor.porch_motion", "binary_sensor.porch_ding"], "height": 0.4 },
                       { "name": "Shed", "stream": "rtsp://192.0.2.10:8554/shed", "triggers": [] } ] }
        """;
        AppSettings s = AppSettings.FromLegacy(old);
        int linked = Discovery.LinkUpgraded(s, Discovery.Find(ha, s, null));

        Assert.Equal(1, linked);
        CameraSettings porch = s.Cameras.Single(c => c.Name == "Porch");
        Assert.Equal("camera.porch_live_view", porch.HaEntity);
        Assert.Equal(VideoSource.Automatic, porch.Video);                    // faster, and still falls back to the old address
        Assert.Equal("rtsp://192.0.2.10:8554/porch", porch.DirectUrl);
        Assert.Equal(new[] { "binary_sensor.porch_motion" }, porch.Motion);   // the user's sensors stay
        Assert.Equal(0.4, porch.Height);
        CameraSettings shed = s.Cameras.Single(c => c.Name == "Shed");       // not in Home Assistant: left alone
        Assert.Null(shed.HaEntity);
        Assert.Equal(VideoSource.Direct, shed.Video);
        Assert.Equal(0, Discovery.LinkUpgraded(s, Discovery.Find(ha, s, null)));   // already linked: nothing to do
        Assert.Empty(fake.ServiceCalls);
    }

    [Fact]
    public void Settings_from_version_1_1_are_recognised()
    {
        string old = """
        { "homeAssistant": "ws://192.0.2.10:8123/api/websocket", "seconds": 30,
          "cameras": [ { "name": "Porch", "stream": "rtsp://192.0.2.10:8554/porch",
                         "triggers": ["binary_sensor.porch_motion", "binary_sensor.porch_ding"],
                         "action": { "label": "Unlock Door", "busy": "Unlocking...", "done": "Door is unlocked",
                                     "entity": "lock.front_door_lock", "service": "lock.unlock", "readyState": "locked", "doneState": "unlocked" },
                         "lensK1": -0.24, "lensK2": -0.02, "aspect": 1.0, "height": 0.36, "priority": 2, "startupSeconds": 4 } ] }
        """;
        AppSettings s = AppSettings.FromLegacy(old);
        Assert.Equal("http://192.0.2.10:8123", s.HomeAssistant);
        Assert.True(s.SetupDone);
        CameraSettings c = Assert.Single(s.Cameras);
        Assert.Equal(new[] { "binary_sensor.porch_motion" }, c.Motion);
        Assert.Equal(new[] { "binary_sensor.porch_ding" }, c.Doorbell);
        Assert.Equal(VideoSource.Direct, c.Video);
        Assert.True(c.Button!.Enabled && c.Button.Confirmed);
        Assert.Equal(-0.24, c.LensK1);
        Assert.Equal(HoldMode.Seconds, c.Hold);

        // the old camera is matched to the one found in Home Assistant through its sensors' device name
        FoundCamera porch = Discovery.Find(ha, s, null).Single(x => x.Name == "Porch");
        Assert.Equal(c.Id, porch.ExistingId);
        Discovery.Apply(s, Discovery.Find(ha, s, null), new[] { porch.Key }, new());
        Assert.Single(s.Cameras);
        Assert.Equal("camera.porch_live_view", s.Cameras[0].HaEntity);
        Assert.True(s.Cameras[0].Button!.Enabled);   // kept as the user had it
    }

    [Fact]
    public async Task A_refused_token_is_tried_once_only()
    {
        await Assert.ThrowsAsync<TokenRefusedException>(() => HaConnection.Open(web, "wrong-token", CancellationToken.None));
        Assert.Equal(1, fake.RefusedLogins);
    }

    [Fact]
    public async Task Pictures_come_back_with_the_token()
    {
        (byte[] data, string type)? p = await HaPictures.Get(web, FakeHa.TestToken, "camera.porch", CancellationToken.None);
        Assert.NotNull(p);
        Assert.Equal("image/png", p!.Value.type);
    }

    [Theory]
    [InlineData("homeassistant.local", "http://homeassistant.local:8123/")]
    [InlineData("homeassistant.local:8123", "http://homeassistant.local:8123/")]
    [InlineData("http://192.0.2.5:8123/", "http://192.0.2.5:8123/")]
    [InlineData("https://ha.example.com", "https://ha.example.com/")]
    [InlineData("ws://192.0.2.5:8123/api/websocket", "http://192.0.2.5:8123/")]
    public void Addresses_are_understood_the_way_people_type_them(string typed, string expected)
    {
        Assert.Equal(expected, HaConnection.ParseAddress(typed).ToString());
    }
}
