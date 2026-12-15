using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using LivingPlanet;
using UnityEngine;

public static class MapValidation
{
    public static void Run()
    {
        HistoryRoundTrip();
        RandomRoundTrip();
        LegacyEruptions();
        SaveRoundTrip();
        SaveRoundTrip(6, false);  // après la géologie
        SaveRoundTrip(27, true);  // compteur déjà incrémenté, dernière phase encore due
        var go = new GameObject("MapValidation");
        try
        {
            var world = go.AddComponent<PlanetWorld>();
            world.Grid = new PlanetGrid(16, 75f);
            world.Sim = new PlanetSim(world.Grid);
            world.Sim.ApplyAge(4.5f);
            world.Sim.Generate(123);
            var view = new PlanetView(world, null);
            typeof(PlanetWorld).GetField("view", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(world, view);
            var color = typeof(PlanetWorld).GetMethod("MapSurfaceColor", BindingFlags.Instance | BindingFlags.NonPublic);
            int c = world.Grid.CellIndex(0, 8, 8);
            var s = world.Sim;
            s.sed[c] = 0f; s.rockT[c] = PlanetSim.Basalt; s.ore[c] = 0;
            s.snow[c] = 0f; s.glacier[c] = 0f; s.lava[c] = 0f;
            s.temp[c] = 15f; s.burn[c] = 0f; s.scar[c] = 0f; s.flux[c] = 0f;

            s.rock[c] = -10f; s.water[c] = 10f; s.waterState.salt[c] = 10f * PlanetSim.OceanSalinity;
            var ocean = (Color)color.Invoke(world, new object[] { c });
            Check(ocean.b > ocean.r * 3f, "Submerged ocean lost its color");
            s.water[c] = 0f;
            var dry = (Color)color.Invoke(world, new object[] { c });
            Check(dry.r > dry.b, "Dry former sea floor is blue");
            s.rock[c] = 10f; s.water[c] = 10f;
            var emerged = (Color)color.Invoke(world, new object[] { c });
            Check(emerged.r > ocean.r * 3f && emerged.r >= emerged.b * 0.8f, "Emerging basalt remains dark ocean blue");

            Debug.Log("MAP VALIDATION PASSED");
        }
        finally { UnityEngine.Object.DestroyImmediate(go); }
    }

    static void LegacyEruptions()
    {
        // En v24, ni les volcans ni les coulées ne contenaient de champ rapid.
        var save = typeof(PlanetSim).Assembly.GetType("LivingPlanet.PlanetSave");
        var read = save.GetMethod("ReadFields", BindingFlags.Static | BindingFlags.NonPublic);
        var flow = typeof(PlanetSim).GetNestedType("LavaFlow", BindingFlags.NonPublic);
        foreach (var type in new[] { typeof(PlanetSim.Volcano), flow })
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                w.Write(type == flow ? 3 : 6);
                w.Write("cell"); w.Write(42);
                if (type == flow)
                {
                    w.Write("steps"); w.Write(2);
                    w.Write("vol"); w.Write(1f);
                }
                else
                {
                    w.Write("age"); w.Write(-700);
                    w.Write("env"); w.Write(0.1f);
                    w.Write("left"); w.Write(100);
                    w.Write("power"); w.Write(0.5f);
                    w.Write("total"); w.Write(100);
                }
            }
            stream.Position = 0;
            object value = Activator.CreateInstance(type);
            using var reader = new BinaryReader(stream);
            read.Invoke(null, new object[] { reader, value, 1000, 24, null, null });
            Check((int)type.GetField("cell").GetValue(value) == 42 && !(bool)type.GetField("rapid").GetValue(value)
                && stream.Position == stream.Length, "Legacy volcano or lava clock changed");
        }
    }

    static void SaveRoundTrip(int phase = 0, bool background = false)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(PlanetWorld);
        var go = new GameObject("SaveValidation");
        var cameraObject = new GameObject("SaveValidationCamera");
        string path = Path.Combine(Path.GetTempPath(), "planet-validation-" + Guid.NewGuid().ToString("N") + ".save");
        try
        {
            var world = go.AddComponent<PlanetWorld>();
            world.resolution = 128; world.radius = 600f;
            world.Grid = new PlanetGrid(world.resolution, world.radius);
            world.Sim = new PlanetSim(world.Grid);
            world.Sim.ApplyAge(world.ageGyr);
            world.Sim.Generate(123);
            world.Sim.debugFactors[(int)PlanetSim.DebugControl.Wind] = 1.25f;
            world.Eco = new Ecosystem(world.Sim, 123);
            world.Eco.PlantInitial();
            world.Fauna = new Fauna(world);
            world.Fauna.Init();
            Check(world.Fauna.Total > 0, "Save test has no active animals");
            int fruitCell = -1;
            for (int c = 0; c < world.Sim.M; c++)
                if (world.Eco.FruitType(c) >= 0) { fruitCell = c; break; }
            Check(fruitCell >= 0, "Save test has no fruiting plant");
            world.Fauna.F.fruit[fruitCell] = 0.073f;
            world.Sim.mantleResidual[fruitCell] = 0.000001f;
            world.Sim.onDisturb = world.Eco.Disturb;
            world.Sim.onLightning = c => { if (world.Sim.moist[c] < 0.6f) world.Eco.Ignite(c); };
            world.Sim.onBlastPlant = world.Eco.Blast;
            world.Sim.onBlastFauna = world.Fauna.KillNear;
            var camera = cameraObject.AddComponent<Camera>();
            type.GetField("cam", instance).SetValue(world, camera);
            type.GetField("view", instance).SetValue(world, new PlanetView(world, camera));
            type.GetField("curSeed", instance).SetValue(world, 123);
            type.GetField("ready", instance).SetValue(world, true);
            type.GetField("planetSavePath", instance).SetValue(world, path);
            var randomType = type.Assembly.GetType("LivingPlanet.PlanetRandom");
            var rng = (System.Random)Activator.CreateInstance(randomType, new object[] { 123 });
            type.GetField("rnd", instance).SetValue(world, rng);
            for (int i = 0; i < 10; i++) rng.NextDouble();
            typeof(PlanetSim).GetProperty("WeatherRandomState", instance).SetValue(world.Sim, 101);
            typeof(PlanetSim).GetProperty("VolcanoRandomState", instance).SetValue(world.Sim, 102);
            typeof(PlanetSim).GetProperty("FireRandomState", instance).SetValue(world.Sim, 103);
            typeof(Ecosystem).GetProperty("RandomState", instance).SetValue(world.Eco, 104);
            typeof(Fauna).GetProperty("RandomState", instance).SetValue(world.Fauna, 105);
            var record = type.GetMethod("RecordStats", instance);
            for (int i = 0; i < 50; i++) record.Invoke(world, null);
            var phaseField = type.GetField("tickPhase", instance);
            var accumField = type.GetField("tickAccum", instance);
            var pausedField = type.GetField("paused", instance);
            var advance = type.GetMethod("AdvanceTickPhase", instance);
            float accumulated = phase == 0 ? 0.375f : 1.375f;
            world.timeScale = 300f;
            world.Sim.fastForward = true;
            accumField.SetValue(world, accumulated);
            for (int i = 0; i < phase; i++) advance.Invoke(world, null);
            // Sauvegarder pendant une poussée, puis pendant les coulées, à mi-chemin entre deux pas.
            int vent = world.Grid.CellIndex(0, 64, 64);
            if (phase != 0)
            {
                world.Sim.TriggerVolcano(vent, 0.8f);
                world.Sim.StepPlayerEruptions(background ? 8.25f : 2.25f);
            }
            pausedField.SetValue(world, true);
            if (background)
            {
                type.GetMethod("StartBackgroundSave", instance).Invoke(world, null);
                Check(type.GetField("backgroundSave", instance).GetValue(world) != null, "Snapshot not started");
            }
            else Check((bool)type.GetMethod("SavePlanet", instance).Invoke(world, null), "Could not save test planet");

            // Continuer pendant que la copie est écrite, puis comparer à la reprise au même instant.
            var step = type.GetMethod("StepOnce", instance);
            void ContinueSimulation()
            {
                if (phase != 0)
                {
                    world.Sim.StepPlayerEruptions(0.05f);
                    Check(world.Sim.TrackedVolcano(out var v, out _, out _) && v.cell == vent && v.rapid &&
                        v.age == (background ? 24 : -37), "Eruption clock or tracked vent lost");
                    world.Sim.StepPlayerEruptions(5f);
                }
                if (phase == 0) accumField.SetValue(world, (float)accumField.GetValue(world) + 1f);
                while (!(bool)advance.Invoke(world, null)) { }
                Check(world.Sim.tick == 1 && (int)phaseField.GetValue(world) == 0 &&
                    (float)accumField.GetValue(world) == 0.375f, "Tick finished at the wrong time");
                for (int i = 0; i < 9; i++) step.Invoke(world, null);
            }
            int[] RandomStates() => new[]
            {
                (int)randomType.GetProperty("State").GetValue(type.GetField("rnd", instance).GetValue(world)),
                (int)typeof(PlanetSim).GetProperty("WeatherRandomState", instance).GetValue(world.Sim),
                (int)typeof(PlanetSim).GetProperty("VolcanoRandomState", instance).GetValue(world.Sim),
                (int)typeof(PlanetSim).GetProperty("FireRandomState", instance).GetValue(world.Sim),
                (int)typeof(Ecosystem).GetProperty("RandomState", instance).GetValue(world.Eco),
                (int)typeof(Fauna).GetProperty("RandomState", instance).GetValue(world.Fauna)
            };
            var savedRandom = RandomStates();
            pausedField.SetValue(world, false);
            ContinueSimulation();
            var expectedRandom = RandomStates();
            var expectedWater = (float[])world.Sim.water.Clone();
            var expectedRock = (float[])world.Sim.rock.Clone();
            var expectedBreath = (float[])world.Sim.animalBreath.Clone();
            var expectedFruit = (float[])world.Fauna.F.fruit.Clone();
            var expectedMantleResidual = (float[])world.Sim.mantleResidual.Clone();
            var expectedAnimals = new Animal[Fauna.Count][];
            Check(world.Fauna.Total > 0, "All animals died before the continuation check");
            for (int sp = 0; sp < Fauna.Count; sp++)
            {
                var pop = world.Fauna.pops[sp];
                expectedAnimals[sp] = new Animal[pop.n];
                Array.Copy(pop.a, expectedAnimals[sp], pop.n);
            }
            if (background)
                Check((bool)type.GetMethod("FinishBackgroundSave", instance).Invoke(world, new object[] { true }),
                    "Background save failed");
            world.timeScale = 1f;
            var load = (IEnumerator)type.GetMethod("LoadPlanet", instance).Invoke(world, new object[] { path });
            while (load.MoveNext()) { }
            Check((bool)type.GetField("ready", instance).GetValue(world), "Could not load test planet");
            Check((int)phaseField.GetValue(world) == phase && (float)accumField.GetValue(world) == accumulated,
                "Tick progress lost at phase " + phase);
            Check((bool)pausedField.GetValue(world) && world.timeScale == 300f && world.Sim.fastForward, "Pause or speed lost");
            type.GetMethod("FocusOn", instance).Invoke(world, new object[] { vent });
            Check((bool)pausedField.GetValue(world) && world.timeScale == 300f, "Focusing an event changed the clock");
            pausedField.SetValue(world, false);
            Check(world.Sim.DebugFactor(PlanetSim.DebugControl.Wind) == 1.25f, "Debug settings were not restored");
            if (phase == 0)
            {
                Check(world.Fauna.F.fruit[fruitCell] == 0.073f, "Fruit stock was not restored");
                Check(world.Sim.mantleResidual[fruitCell] == 0.000001f, "Mantle residual was not restored");
            }
            Check(RandomStates().SequenceEqual(savedRandom), "Random states were not restored");
            var climate = (Array)type.GetField("sClimate", instance).GetValue(world);
            var seriesType = type.GetNestedType("Series", BindingFlags.NonPublic);
            Check((int)seriesType.GetField("ln").GetValue(climate.GetValue(0)) == 1, "Saved long history was not restored");
            ContinueSimulation();
            Check(RandomStates().SequenceEqual(expectedRandom), "Random states diverged after reload");
            for (int c = 0; c < world.Sim.M; c++)
                Check(world.Sim.water[c] == expectedWater[c] && world.Sim.rock[c] == expectedRock[c] &&
                    world.Sim.animalBreath[c] == expectedBreath[c] && world.Fauna.F.fruit[c] == expectedFruit[c] &&
                    world.Sim.mantleResidual[c] == expectedMantleResidual[c],
                    "Simulation diverged after reload at cell " + c);
            for (int sp = 0; sp < Fauna.Count; sp++)
            {
                var pop = world.Fauna.pops[sp];
                Check(pop.n == expectedAnimals[sp].Length, "Fauna population diverged after reload");
                for (int i = 0; i < pop.n; i++)
                    Check(pop.a[i].Equals(expectedAnimals[sp][i]), "Animal state diverged after reload");
            }

            if (phase != 0 || background) return;
            CheckTickProgressReader(world);

            Check((bool)type.GetMethod("SavePlanet", instance).Invoke(world, null), "Could not save version 22 migration test");
            ConvertToVersion22WithoutDebug(path, world);
            phaseField.SetValue(world, 6);
            accumField.SetValue(world, 1.375f);
            load = (IEnumerator)type.GetMethod("LoadPlanet", instance).Invoke(world, new object[] { path });
            while (load.MoveNext()) { }
            Check((bool)type.GetField("ready", instance).GetValue(world), "Could not load version 22 without debug settings");
            Check((int)phaseField.GetValue(world) == 0 && (float)accumField.GetValue(world) == 0f,
                "Legacy save inherited progress from a different planet");
            foreach (float factor in world.Sim.debugFactors)
                Check(factor == 1f, "Version 22 did not use default debug settings");

            var rateField = typeof(PlanetSim).GetField("rate", instance);
            var normField = typeof(PlanetSim).GetField("speedNorm", instance);
            var accField = typeof(PlanetSim).GetField("acc", instance);
            var rates = (float[])rateField.GetValue(world.Sim);
            for (int p = 0; p < rates.Length; p++) rates[p] *= 0.25f;
            world.Sim.plateSpeed *= 0.25f;
            normField.SetValue(world.Sim, (float)normField.GetValue(world.Sim) * 4f);
            var acc = (float[])accField.GetValue(world.Sim);
            float oldRate = rates[0], oldSpeed = world.Sim.plateSpeed, oldAcc = acc[0];
            Check((bool)type.GetMethod("SavePlanet", instance).Invoke(world, null), "Could not save legacy test planet");
            byte[] data;
            using (var file = File.OpenRead(path))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            using (var buffer = new MemoryStream())
            {
                gzip.CopyTo(buffer);
                data = buffer.ToArray();
            }
            data = WithoutTickProgress(data);
            int currentVersion = BitConverter.ToInt32(data, 4);
            int footer = BitConverter.ToInt32(data, data.Length - 4);
            Array.Copy(BitConverter.GetBytes(15), 0, data, 4, 4);
            Array.Copy(BitConverter.GetBytes(footer ^ currentVersion ^ 15), 0, data, data.Length - 4, 4);
            // Le nom de la planète n'existe que depuis la version 17, dans l'aperçu puis dans l'en-tête : une
            // vraie sauvegarde en version 15 n'en contient aucun, sinon toute la lecture se décale.
            const int previewName = 4 + 4 + 4 * 4;
            data = RemoveString(data, previewName);
            const int headerName = previewName + PreviewPixelBytes + 5 * 4;
            data = RemoveString(data, headerName);
            using (var file = File.Create(path))
            using (var gzip = new GZipStream(file, CompressionMode.Compress))
                gzip.Write(data, 0, data.Length);
            load = (IEnumerator)type.GetMethod("LoadPlanet", instance).Invoke(world, new object[] { path });
            while (load.MoveNext()) { }
            Check((bool)type.GetField("ready", instance).GetValue(world), "Could not load version 15 planet");
            rates = (float[])rateField.GetValue(world.Sim);
            acc = (float[])accField.GetValue(world.Sim);
            Check(Mathf.Abs(world.Sim.plateSpeed - oldSpeed * 4f) < 1e-6f &&
                Mathf.Abs(rates[0] - oldRate * 4f) < 1e-7f && acc[0] == oldAcc,
                "Version 15 plate drift was not migrated correctly");
            Check((bool)type.GetMethod("SavePlanet", instance).Invoke(world, null), "Could not save migrated planet");
            load = (IEnumerator)type.GetMethod("LoadPlanet", instance).Invoke(world, new object[] { path });
            while (load.MoveNext()) { }
            Check((bool)type.GetField("ready", instance).GetValue(world), "Could not reload migrated planet");
            rates = (float[])rateField.GetValue(world.Sim);
            acc = (float[])accField.GetValue(world.Sim);
            Check(Mathf.Abs(world.Sim.plateSpeed - oldSpeed * 4f) < 1e-6f &&
                Mathf.Abs(rates[0] - oldRate * 4f) < 1e-7f && acc[0] == oldAcc,
                "Plate drift migration was applied again");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(go);
            UnityEngine.Object.DestroyImmediate(cameraObject);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    static void CheckTickProgressReader(PlanetWorld world)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(PlanetWorld);
        var read = type.GetMethod("ReadTickProgress", flags);
        void Read(int version, int phase, float acc)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (var reader = new BinaryReader(stream))
            {
                writer.Write(phase);
                writer.Write(acc);
                stream.Position = 0;
                read.Invoke(world, new object[] { reader, version });
                Check(stream.Position == (version < 24 ? 0 : 8), "Unexpected clock size");
            }
        }
        foreach (var invalid in new[] { (-1, 1f), (28, 1f), (0, float.NaN), (0, -1f), (0, 7f), (6, 0.5f) })
        {
            try { Read(24, invalid.Item1, invalid.Item2); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { continue; }
            throw new Exception("Invalid tick progress accepted: " + invalid);
        }
        Read(23, 128, 600f); // Les premiers octets de la v23 sont la résolution et le rayon.
        Check((int)type.GetField("tickPhase", flags).GetValue(world) == 0 &&
            (float)type.GetField("tickAccum", flags).GetValue(world) == 0f, "Legacy clock was not reset");
    }

    static void ConvertToVersion22WithoutDebug(string path, PlanetWorld world)
    {
        var save = typeof(PlanetSim).Assembly.GetType("LivingPlanet.PlanetSave");
        var writeObject = save.GetMethod("WriteObject");
        var fields = (FieldInfo[])save.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { typeof(PlanetSim) });
        var writeValue = save.GetMethod("WriteValue", BindingFlags.Static | BindingFlags.NonPublic);
        byte[] fullSim, oldSim, tail;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writeObject.Invoke(null, new object[] { writer, world.Sim });
            fullSim = stream.ToArray();
        }
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            var legacyFields = fields.Where(f => f.Name != "debugFactors" &&
                f.Name != "trackedVolcano" && f.Name != "eruptionSteps").ToArray();
            writer.Write(legacyFields.Length);
            foreach (var field in legacyFields)
            {
                writer.Write(field.Name);
                writeValue.Invoke(null, new object[] { writer, field.FieldType, field.GetValue(world.Sim) });
            }
            oldSim = stream.ToArray();
        }
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            foreach (object value in new object[] { world.Eco, world.Fauna, world.Fauna.F, world.Sim.waterState })
                writeObject.Invoke(null, new object[] { writer, value });
            tail = stream.ToArray();
        }
        byte[] data;
        using (var file = File.OpenRead(path))
        using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var stream = new MemoryStream()) { gzip.CopyTo(stream); data = stream.ToArray(); }
        data = WithoutTickProgress(data);
        int offset = data.Length - 4 - tail.Length - fullSim.Length;
        Check(offset >= 8, "Could not locate simulation in test save");
        for (int i = 0; i < fullSim.Length; i++)
            Check(data[offset + i] == fullSim[i], "Test save simulation does not match its live state");
        int version = BitConverter.ToInt32(data, 4), footer = BitConverter.ToInt32(data, data.Length - 4);
        Array.Copy(BitConverter.GetBytes(22), 0, data, 4, 4);
        Array.Copy(BitConverter.GetBytes(footer ^ version ^ 22), 0, data, data.Length - 4, 4);
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        {
            gzip.Write(data, 0, offset);
            gzip.Write(oldSim, 0, oldSim.Length);
            gzip.Write(data, offset + fullSim.Length, data.Length - offset - fullSim.Length);
        }
    }

    // Retire les deux champs de la v24 juste après l'aperçu pour construire les anciens fichiers.
    static byte[] WithoutTickProgress(byte[] data)
    {
        using (var stream = new MemoryStream(data))
        using (var r = new BinaryReader(stream))
        {
            stream.Position = 4 + 4 + 4 * 4;
            r.ReadString();
            int offset = (int)stream.Position + PreviewPixelBytes;
            const int size = sizeof(int) + sizeof(float);
            Array.Copy(data, offset + size, data, offset, data.Length - offset - size);
            Array.Resize(ref data, data.Length - size);
            return data;
        }
    }

    // Aperçu de sauvegarde : 128 x 64 pixels, 3 octets par pixel.
    const int PreviewPixelBytes = 128 * 64 * 3;

    // Retire une chaîne écrite par BinaryWriter (longueur sur un octet, donc moins de 128 octets, puis le texte).
    static byte[] RemoveString(byte[] data, int offset)
    {
        int length = data[offset];
        Check(length < 128, "Test string is too long to strip from the legacy save");
        var result = new byte[data.Length - 1 - length];
        Array.Copy(data, 0, result, 0, offset);
        Array.Copy(data, offset + 1 + length, result, offset, result.Length - offset);
        return result;
    }

    static void RandomRoundTrip()
    {
        var type = typeof(PlanetWorld).Assembly.GetType("LivingPlanet.PlanetRandom");
        var first = (System.Random)Activator.CreateInstance(type, new object[] { 123 });
        for (int i = 0; i < 53; i++) first.NextDouble();
        int state = (int)type.GetProperty("State").GetValue(first);
        var restored = (System.Random)Activator.CreateInstance(type, new object[] { 456 });
        type.GetProperty("State").SetValue(restored, state);
        for (int i = 0; i < 100; i++)
            Check(first.Next(1000) == restored.Next(1000) && first.NextDouble() == restored.NextDouble(),
                "Random sequence did not resume from saved state");
    }

    static void HistoryRoundTrip()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var world = typeof(PlanetWorld);
        var seriesType = world.GetNestedType("Series", BindingFlags.NonPublic);
        var source = Array.CreateInstance(seriesType, 1);
        var item = Activator.CreateInstance(seriesType, true);
        seriesType.GetField("name").SetValue(item, "test");
        seriesType.GetField("unit").SetValue(item, "");
        var add = seriesType.GetMethod("AddLong");
        for (int i = 0; i < 2003; i++) add.Invoke(item, new object[] { (float)i });
        source.SetValue(item, 0);
        var write = world.GetMethod("WriteSeries", flags);
        var read = world.GetMethod("ReadSeries", flags);
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        using (var reader = new BinaryReader(stream))
        {
            write.Invoke(null, new object[] { writer, source });
            stream.Position = 0;
            var loaded = (Array)read.Invoke(null, new object[] { reader, 12 });
            var restored = loaded.GetValue(0);
            Check((int)seriesType.GetField("ln").GetValue(restored) == 2000, "Long history count lost");
            var at = seriesType.GetMethod("LongAt");
            Check((float)at.Invoke(restored, new object[] { 0 }) == 3f &&
                (float)at.Invoke(restored, new object[] { 1999 }) == 2002f, "Wrapped long history lost");
        }
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        using (var reader = new BinaryReader(stream))
        {
            writer.Write(true); writer.Write(1); writer.Write("legacy"); writer.Write("");
            for (int i = 0; i < 4; i++) writer.Write(1f);
            writer.Write(1); writer.Write(0);
            for (int i = 0; i < 576; i++) writer.Write(i == 0 ? 42f : 0f);
            stream.Position = 0;
            var loaded = (Array)read.Invoke(null, new object[] { reader, 11 });
            var restored = loaded.GetValue(0);
            Check((int)seriesType.GetField("ln").GetValue(restored) == 0 &&
                ((float[])seriesType.GetField("v").GetValue(restored))[0] == 42f,
                "Legacy short history was not preserved");
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
