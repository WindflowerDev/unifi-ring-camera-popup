namespace CameraPopup;

// One real camera, made from one or more Home Assistant camera entries
class FoundCamera
{
    public string Key = "";                 // the live camera entity
    public string Name = "";
    public string? DeviceId, Platform, Model;
    public List<string> StreamTypes = new();
    public string? PictureEntity;           // a still-picture entry when there is one, so the card never wakes a doorbell
    public List<string> Merged = new();     // other entries folded into this one
    public List<string> Motion = new(), Doorbell = new();
    public List<string> People = new(), Vehicles = new();   // smart detections, e.g. UniFi "Person detected"
    public bool SensorsFromNamesake;        // sensors came from another device with the same name, not the camera's own
    public DoorSuggestion? Suggestion;
    public string? MaybeSameAs;             // Key of another camera that might be the same one: the user decides
    public UniFiCamera? UniFi;
    public bool UniFiByName;                // matched by name rather than by network (MAC) address
    public string? ExistingId;              // already in Settings
}

class DoorSuggestion
{
    public string Entity = "", Name = "", Kind = "";   // Kind: lock or garage
}

static class Discovery
{
    static readonly string[] SuffixWords = { "live view", "high resolution channel", "medium resolution channel", "low resolution channel",
        "high resolution", "medium resolution", "low resolution", "snapshot", "last recording", "camera" };

    public static string Normal(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    static string CleanName(string friendly)
    {
        string n = friendly.Trim();
        foreach (string w in SuffixWords)
            if (n.EndsWith(" " + w, StringComparison.OrdinalIgnoreCase)) return n[..^(w.Length + 1)].Trim();
        return n;
    }

    public static List<FoundCamera> Find(HaSnapshot ha, AppSettings settings, List<UniFiCamera>? unifi)
    {
        Dictionary<string, HaEntity> byId = ha.Entities.ToDictionary(e => e.EntityId);
        List<HaEntity> cams = ha.Entities.Where(e => e.Domain == "camera" && !e.Hidden).ToList();
        bool Live(HaEntity e) => ha.StreamTypes.TryGetValue(e.EntityId, out List<string>? t) && t.Count > 0;
        string DeviceName(string? id) => id != null && ha.Devices.TryGetValue(id, out HaDevice? d) ? d.Name : "";

        // 1. live entries, one per device (a package camera on a doorbell counts as its own camera)
        List<FoundCamera> found = new();
        foreach (IGrouping<string, HaEntity> g in cams.Where(Live).GroupBy(e => (e.DeviceId ?? e.EntityId) + (e.EntityId.Contains("package") ? "#package" : "")))
        {
            List<HaEntity> list = g.OrderBy(e => e.EntityId.Contains("high") ? 0 : e.EntityId.Contains("medium") ? 1 : 2).ThenBy(e => e.EntityId).ToList();
            HaEntity main = list[0];
            string dn = DeviceName(main.DeviceId);
            FoundCamera f = new()
            {
                Key = main.EntityId,
                Name = dn.Length > 0 ? dn + (main.EntityId.Contains("package") ? " Package" : "") : CleanName(main.Name),
                DeviceId = main.DeviceId,
                Platform = main.Platform,
                Model = main.DeviceId != null && ha.Devices.TryGetValue(main.DeviceId, out HaDevice? dev) ? dev.Model : null,
                StreamTypes = ha.StreamTypes[main.EntityId],
            };
            f.Merged.AddRange(list.Skip(1).Select(e => e.EntityId));
            found.Add(f);
        }

        // 2. entries without live video are hidden, but lend their picture: same device first, then same name
        foreach (HaEntity still in cams.Where(e => !Live(e)))
        {
            FoundCamera? f = found.FirstOrDefault(x => x.DeviceId != null && x.DeviceId == still.DeviceId)
                ?? found.FirstOrDefault(x => Normal(x.Name) == Normal(DeviceName(still.DeviceId).Length > 0 ? DeviceName(still.DeviceId) : CleanName(still.Name)));
            if (f == null) continue;
            f.Merged.Add(still.EntityId);
            bool sameDevice = f.DeviceId != null && f.DeviceId == still.DeviceId;
            if (f.PictureEntity == null || sameDevice) f.PictureEntity = still.EntityId;
        }
        foreach (FoundCamera f in found)
            if (f.PictureEntity == null && f.Platform != "ring") f.PictureEntity = f.Key;   // a Ring live view would wake the doorbell

        // 3. two live cameras with the same name from different devices: merge if the user said so, else ask
        for (int i = 0; i < found.Count; i++)
            for (int j = i + 1; j < found.Count; j++)
            {
                FoundCamera a = found[i], b = found[j];
                if (Normal(a.Name) != Normal(b.Name)) continue;
                if (Said(settings.Same, a.Key, b.Key))
                {
                    a.Merged.Add(b.Key);
                    a.Merged.AddRange(b.Merged);
                    a.PictureEntity ??= b.PictureEntity;
                    found.RemoveAt(j--);
                }
                else if (!Said(settings.NotSame, a.Key, b.Key)) b.MaybeSameAs = a.Key;
            }

        // 4. motion and doorbell sensors on the camera's own device; if it has none, on a device with the same name
        foreach (FoundCamera f in found)
        {
            AddSensors(f, ha.Entities.Where(e => f.DeviceId != null && e.DeviceId == f.DeviceId));
            if (f.Motion.Count == 0 && f.Doorbell.Count == 0)
            {
                HashSet<string> namesakes = ha.Devices.Values.Where(d => d.Id != f.DeviceId && Normal(d.Name) == Normal(f.Name)).Select(d => d.Id).ToHashSet();
                AddSensors(f, ha.Entities.Where(e => e.DeviceId != null && namesakes.Contains(e.DeviceId)));
                f.SensorsFromNamesake = f.Motion.Count + f.Doorbell.Count > 0;
            }
        }

        // 5. a door or garage to suggest for the button. Never switched on here: the user confirms it later.
        HashSet<string> tracked = ha.Entities.Where(e => e.Domain == "device_tracker" && e.DeviceId != null).Select(e => e.DeviceId!).ToHashSet();
        List<HaEntity> doors = ha.Entities.Where(e => !e.Hidden && (e.Domain == "lock" || (e.Domain == "cover" && e.DeviceClass is "garage" or "gate" or "door"))).ToList();
        foreach (FoundCamera f in found) f.Suggestion = Suggest(f, doors, tracked, ha);

        // 6. UniFi direct video: matched by network address, or by name when that's missing
        if (unifi != null)
            foreach (FoundCamera f in found)
            {
                HaDevice? d = f.DeviceId != null && ha.Devices.TryGetValue(f.DeviceId, out HaDevice? x) ? x : null;
                f.UniFi = unifi.FirstOrDefault(u => u.Mac.Length > 0 && d != null && d.Macs.Contains(u.Mac));
                if (f.UniFi == null)
                {
                    f.UniFi = unifi.FirstOrDefault(u => Normal(u.Name) == Normal(f.Name));
                    f.UniFiByName = f.UniFi != null;
                }
            }

        // 7. cameras already in Settings, including ones kept from cameras.json (which only knew sensor names)
        foreach (FoundCamera f in found)
        {
            HashSet<string> mine = f.Merged.Append(f.Key).Concat(f.Motion).Concat(f.Doorbell).ToHashSet();
            CameraSettings? c = settings.Cameras.FirstOrDefault(c => c.HaEntity != null && mine.Contains(c.HaEntity))
                ?? settings.Cameras.FirstOrDefault(c => c.HaEntity == null && (Normal(c.Name) == Normal(f.Name)
                    || c.Motion.Concat(c.Doorbell).Any(t => mine.Contains(t) || (byId.TryGetValue(t, out HaEntity? te) && Normal(DeviceName(te.DeviceId)) == Normal(f.Name)))));
            f.ExistingId = c?.Id;
        }
        return found.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static bool Said(List<List<string>> pairs, string a, string b) =>
        pairs.Any(p => p.Count == 2 && ((p[0] == a && p[1] == b) || (p[0] == b && p[1] == a)));

    static void AddSensors(FoundCamera f, IEnumerable<HaEntity> entities)
    {
        foreach (HaEntity e in entities.Where(e => !e.Hidden))
        {
            if (e.Domain == "event" && e.DeviceClass == "doorbell") f.Doorbell.Add(e.EntityId);
            else if (e.Domain == "event" && e.DeviceClass == "motion") f.Motion.Add(e.EntityId);
            else if (IsPerson(e)) f.People.Add(e.EntityId);
            else if (IsVehicle(e)) f.Vehicles.Add(e.EntityId);
            else if (e.Domain == "binary_sensor" && e.DeviceClass != "motion" && AppSettings.LooksLikeDoorbell(e.EntityId)) f.Doorbell.Add(e.EntityId);
            else if (e.Domain == "binary_sensor" && (e.DeviceClass == "motion" || (e.DeviceClass == null && e.EntityId.EndsWith("_motion")))) f.Motion.Add(e.EntityId);
        }
    }

    // Smart detections: UniFi Protect names them binary_sensor.<camera>_person_detected, Reolink binary_sensor.<camera>_person
    static bool IsPerson(HaEntity e) => e.Domain == "binary_sensor" && (e.EntityId.EndsWith("_person_detected") || e.EntityId.EndsWith("_person"));
    static bool IsVehicle(HaEntity e) => e.Domain == "binary_sensor" && (e.EntityId.EndsWith("_vehicle_detected") || e.EntityId.EndsWith("_vehicle"));

    // Refreshes a saved camera's person and vehicle sensors from its own device. True when they changed.
    public static bool UpdateDetections(CameraSettings c, HaSnapshot ha)
    {
        if (c.HaDevice == null) return false;
        List<HaEntity> mine = ha.Entities.Where(e => !e.Hidden && e.DeviceId == c.HaDevice).ToList();
        List<string> people = mine.Where(IsPerson).Select(e => e.EntityId).OrderBy(x => x).ToList();
        List<string> vehicles = mine.Where(IsVehicle).Select(e => e.EntityId).OrderBy(x => x).ToList();
        if (people.SequenceEqual(c.People) && vehicles.SequenceEqual(c.Vehicles)) return false;
        c.People = people;
        c.Vehicles = vehicles;
        return true;
    }

    static readonly string[] NotADoor = { "charge", "charging", "cable", "trunk", "frunk", "window", "vehicle", "car ", "tailgate", "boot", "child" };

    static DoorSuggestion? Suggest(FoundCamera f, List<HaEntity> doors, HashSet<string> tracked, HaSnapshot ha)
    {
        string cam = f.Name.ToLowerInvariant();
        HashSet<string> camWords = cam.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToHashSet();
        string? camArea = f.DeviceId != null && ha.Devices.TryGetValue(f.DeviceId, out HaDevice? cd) ? cd.AreaId : null;
        List<(HaEntity e, int score)> scored = new();
        foreach (HaEntity d in doors)
        {
            if (d.DeviceId != null && tracked.Contains(d.DeviceId)) continue;   // a car or phone, not a house door
            string name = d.Name.ToLowerInvariant();
            if (NotADoor.Any(w => name.Contains(w) || d.EntityId.Contains(w.Trim()))) continue;
            int score = 0;
            string? area = d.AreaId ?? (d.DeviceId != null && ha.Devices.TryGetValue(d.DeviceId, out HaDevice? dd) ? dd.AreaId : null);
            if (camArea != null && area == camArea) score += 3;
            score += 2 * name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(w => camWords.Contains(w) && w != "door");
            if (d.Domain == "lock" && f.Doorbell.Count > 0) score += 2;   // a doorbell is usually by a locked door
            if (d.Domain == "lock" && (name.Contains("front") || name.Contains("entry") || name.Contains("smart lock"))) score += 1;
            if (d.Domain == "cover" && d.DeviceClass == "garage" && (cam.Contains("driveway") || cam.Contains("garage"))) score += 3;
            if (score >= 2) scored.Add((d, score));
        }
        if (scored.Count == 0) return null;
        scored.Sort((a, b) => b.score.CompareTo(a.score));
        if (scored.Count > 1 && scored[0].score == scored[1].score) return null;   // no clear favourite: the user picks
        HaEntity best = scored[0].e;
        return new DoorSuggestion { Entity = best.EntityId, Name = best.Name, Kind = best.Domain == "lock" ? "lock" : "garage" };
    }

    // Turns ticked cards into cameras in Settings. Existing cameras keep everything the user set; new ones get suggestions only.
    public static void Apply(AppSettings s, List<FoundCamera> found, IEnumerable<string> chosen, Dictionary<string, (int w, int h)> pictureSizes)
    {
        HashSet<string> keep = chosen.ToHashSet();
        foreach (FoundCamera f in found)
        {
            if (!keep.Contains(f.Key))
            {
                if (f.ExistingId == null && !s.Hidden.Contains(f.Key)) s.Hidden.Add(f.Key);
                if (f.ExistingId != null) s.Cameras.RemoveAll(c => c.Id == f.ExistingId);
                continue;
            }
            s.Hidden.Remove(f.Key);
            CameraSettings? c = f.ExistingId == null ? null : s.Cameras.FirstOrDefault(x => x.Id == f.ExistingId);
            if (c == null)
            {
                c = new CameraSettings
                {
                    Id = UniqueId(s, CameraSettings.MakeId(f.Name)),
                    Name = f.Name,
                    Motion = f.Motion.ToList(),
                    Doorbell = f.Doorbell.ToList(),
                    ShowWhen = f.Doorbell.Count > 0 && f.Motion.Count > 0 ? ShowWhen.Both : f.Doorbell.Count > 0 ? ShowWhen.Doorbell : ShowWhen.Motion,
                    Hold = f.Doorbell.Count > 0 && f.Platform == "ring" ? HoldMode.Seconds : HoldMode.UntilMotionStops,   // Ring doesn't report when motion ends
                    Height = f.Doorbell.Count > 0 ? 0.36 : 0.25,
                    Priority = f.Doorbell.Count > 0 ? 2 : 1,
                    StartupSeconds = f.Platform == "ring" ? 4 : 1,
                };
                if (f.Suggestion != null)
                    c.Button = ButtonSettings.For(f.Suggestion.Entity, f.Suggestion.Name);   // off and unconfirmed
                s.Cameras.Add(c);
            }
            LinkOne(c, f);
            if (f.PictureEntity != null && pictureSizes.TryGetValue(f.PictureEntity, out (int w, int h) size) && size.h > 0)
                if (f.ExistingId == null) c.Aspect = Math.Round((double)size.w / size.h, 4);
        }
        s.SetupDone = true;
    }

    // Ties cameras carried over from 1.1 to their Home Assistant camera, without asking anything else.
    // Sensors, buttons, sizes and everything the user set stay as they are. Returns how many were linked.
    public static int LinkUpgraded(AppSettings s, List<FoundCamera> found)
    {
        int n = 0;
        foreach (FoundCamera f in found)
        {
            CameraSettings? c = f.ExistingId == null ? null : s.Cameras.FirstOrDefault(x => x.Id == f.ExistingId);
            if (c == null || c.HaEntity != null) continue;
            LinkOne(c, f);
            n++;
        }
        return n;
    }

    static void LinkOne(CameraSettings c, FoundCamera f)
    {
        // A 1.1 camera came with "a direct address" only because 1.1 had nothing else. Once linked, Automatic is faster
        // and still falls back to that address.
        if (c.HaEntity == null && c.Video == VideoSource.Direct && c.DirectUrl != null) c.Video = VideoSource.Automatic;
        c.Picture = f.PictureEntity;
        c.HaEntity = f.Key;
        c.HaDevice = f.DeviceId;
        c.UniFiId = f.UniFi?.Id;
        c.People = f.People.OrderBy(x => x).ToList();
        c.Vehicles = f.Vehicles.OrderBy(x => x).ToList();
    }

    static string UniqueId(AppSettings s, string id)
    {
        string t = id;
        for (int n = 2; s.Cameras.Any(c => c.Id == t); n++) t = id + "-" + n;
        return t;
    }
}
