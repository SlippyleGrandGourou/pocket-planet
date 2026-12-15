using System;
using System.IO;
using System.Reflection;
using LivingPlanet;
using UnityEngine;

// Exécutable en batch Unity avec -executeMethod TectonicValidation.Run.
public static class TectonicValidation
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    sealed class ZeroRandom : System.Random
    {
        public override double NextDouble() { return 0d; }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static PlanetSim MakePlanet()
    {
        var s = new PlanetSim(new PlanetGrid(16, 75f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        s.plateSpeed = 0.016f;
        Array.Clear(s.plate, 0, s.plate.Length);
        Array.Clear(s.conv, 0, s.conv.Length);
        Array.Clear(s.rift, 0, s.rift.Length);
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        axes[0] = Vector3.up;
        rates[0] = 0.03f;
        return s;
    }

    static void Move(PlanetSim s, float dt)
    {
        typeof(PlanetSim).GetMethod("AdvectCrust", Private).Invoke(s, new object[] { dt });
    }

    static double Solid(PlanetSim s)
    {
        double result = 0;
        for (int c = 0; c < s.M; c++)
            result += (s.rock[c] - s.magmaInflation[c] + s.sed[c]) * (double)s.G.Area[c];
        return result;
    }

    static double SolidWithMantle(PlanetSim s)
    {
        double result = Solid(s);
        for (int c = 0; c < s.M; c++) result += s.mantleSolid[c] * (double)s.G.Area[c];
        return result;
    }

    // AdvectCrust peut puiser dans le manteau aux dorsales et sous les vallées plissées.
    // Les pas isolés n'incluent ni le brassage du manteau ni le rééquilibrage global.
    static void MoveWithMantle(PlanetSim s, int steps, float dt, bool expectFolds)
    {
        double crust = Solid(s), total = SolidWithMantle(s);
        var previous = (float[])s.mantleSolid.Clone();
        var zone = typeof(PlanetSim).GetField("foldZone", Private);
        var band = typeof(PlanetSim).GetField("foldBandpass", Private);
        bool uplift = false;
        for (int i = 0; i < steps; i++)
        {
            Move(s, dt);
            var compression = (float[])zone.GetValue(s);
            var folds = (float[])band.GetValue(s);
            for (int c = 0; c < s.M; c++)
            {
                float remaining = s.mantleSolid[c];
                if (remaining == previous[c]) continue;
                Check(remaining >= 0f && remaining < previous[c], "Invalid mantle draw during crust transport");
                if (s.rift[c] <= 0.05f)
                {
                    Check(expectFolds && compression[c] > 0.04f && folds[c] < 0f,
                        "Crust grew away from an active rift or fold valley");
                    uplift = true;
                }
                previous[c] = remaining;
            }
        }
        double gain = Solid(s) - crust, error = SolidWithMantle(s) - total;
        Debug.Log($"CRUST BUDGET gain={gain:F3} mantle={error - gain:F3} error={error:F5}");
        // Conserver la tolérance rapportée à la croûte seule, même si le manteau est beaucoup plus volumineux.
        Check(Math.Abs(error) < Math.Abs(crust) * 0.00002, "Crust and mantle volume changed");
        if (expectFolds) Check(uplift && gain > 0d, "Fold valleys received no mantle material");
    }

    static void StepWorld(PlanetSim s, System.Random random, bool geology)
    {
        s.StepClimate();
        s.StepOcean();
        s.StepHydro(); s.StepGroundwater();
        s.StepIce(random);
        if (geology) { s.StepGeology(); s.StepLithification(); s.StepTectonics(); }
        s.StepCoastline();
        s.tick++;
    }

    static void SeaState(PlanetSim s, out float oceanFraction, out float lowest)
    {
        double area = 0, ocean = 0;
        lowest = float.MaxValue;
        for (int c = 0; c < s.M; c++)
        {
            area += s.G.Area[c];
            if (s.IsOcean(c)) ocean += s.G.Area[c];
            lowest = Mathf.Min(lowest, s.Ground(c));
        }
        oceanFraction = (float)(ocean / area);
    }

    // Altitude au-dessus de la mer dépassée par le dixième le plus haut des terres : mesure la hauteur des reliefs.
    static float HighLand(PlanetSim s) { return LandHeight(s, 0.9f); }

    static float LandHeight(PlanetSim s, float quantile)
    {
        var heights = new System.Collections.Generic.List<float>();
        for (int c = 0; c < s.M; c++)
            if (s.Ground(c) > s.SeaLevel) heights.Add(s.Ground(c) - s.SeaLevel);
        if (heights.Count == 0) return 0f;
        heights.Sort();
        return heights[(int)(quantile * (heights.Count - 1))];
    }

    // Sur plusieurs décennies, la tectonique ne doit ni vider les océans ni creuser de fosse sans fond : les
    // frontières divergentes emportent la croûte, il faut qu'elle soit remplacée au même rythme.
    static void LongTermSeaLevel()
    {
        const int years = 40;
        var s = new PlanetSim(new PlanetGrid(48, 1200f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        var random = new System.Random(7);
        for (int i = 0; i < 300; i++) StepWorld(s, random, false);
        float seaBefore = s.SeaLevel, oceanBefore, lowestBefore, highBefore = HighLand(s);
        double geologyBefore, waterBefore, saltBefore, geologyAfter, waterAfter, saltAfter;
        double unweighted;
        s.MaterialIndices(out unweighted, out waterBefore, out saltBefore, out geologyBefore);
        string peaksBefore = LandHeight(s, 0.5f) + "/" + LandHeight(s, 0.99f) + "/" + LandHeight(s, 1f);
        SeaState(s, out oceanBefore, out lowestBefore);
        for (int i = 0; i < years * PlanetSim.TicksPerYear; i++) StepWorld(s, random, true);
        float oceanAfter, lowestAfter;
        SeaState(s, out oceanAfter, out lowestAfter);
        string measured = "sea " + seaBefore + " -> " + s.SeaLevel + ", ocean " + oceanBefore + " -> " + oceanAfter +
            ", lowest " + lowestBefore + " -> " + lowestAfter;
        float highAfter = HighLand(s);
        measured += ", high land " + highBefore + " -> " + highAfter + ", median/p99/max " + peaksBefore + " -> " +
            LandHeight(s, 0.5f) + "/" + LandHeight(s, 0.99f) + "/" + LandHeight(s, 1f);
        s.MaterialIndices(out unweighted, out waterAfter, out saltAfter, out geologyAfter);
        measured += ", geology " + geologyBefore + " -> " + geologyAfter + ", water " + waterBefore + " -> " + waterAfter;
        double mantle = 0, area = 0;
        for (int c = 0; c < s.M; c++) { mantle += s.mantleSolid[c] * (double)s.G.Area[c]; area += s.G.Area[c]; }
        measured += ", mantle mean " + (mantle / area);
        Debug.Log("LONG TERM SEA LEVEL years=" + years + " " + measured);
        Check(Mathf.Abs(s.SeaLevel - seaBefore) < 5f, "Sea level drifted over " + years + " years: " + measured);
        Check(Mathf.Abs(oceanAfter - oceanBefore) < 0.06f, "Ocean area drifted over " + years + " years: " + measured);
        Check(Mathf.Abs(highAfter - highBefore) < highBefore * 0.15f, "Relief height drifted over " + years + " years: " + measured);
        Check(lowestAfter > lowestBefore - 30f, "Tectonics dug a bottomless trench over " + years + " years: " + measured);
    }

    static double Sediment(PlanetSim s, int material = -1)
    {
        double result = 0;
        for (int c = 0; c < s.M; c++)
            result += s.sed[c] * (double)s.G.Area[c] * (material < 0 ? 1f : s.mix[c * 4 + material]);
        return result;
    }

    static void FlatRotation()
    {
        var s = MakePlanet();
        double area = 0;
        for (int c = 0; c < s.M; c++)
        {
            area += s.G.Area[c];
            s.rock[c] = 40f; s.sed[c] = 2f; s.magmaInflation[c] = 0f;
        }
        double expected = 4.0 * Math.PI * s.G.Radius * s.G.Radius;
        Check(Math.Abs(area - expected) < expected * 1e-6, "Cell areas do not cover the sphere");
        for (int i = 0; i < 50; i++) Move(s, 0.1f);
        for (int c = 0; c < s.M; c++)
        {
            Check(Math.Abs(s.rock[c] - 40f) < 0.002f, "Rigid rotation deformed uniform crust");
            Check(Math.Abs(s.sed[c] - 2f) < 0.0001f, "Rigid rotation deformed uniform sediment");
        }
    }

    static void MaterialTransport()
    {
        var s = MakePlanet();
        double solid = Solid(s), sediment = Sediment(s);
        double geology, water, salt, weightedBefore;
        s.MaterialIndices(out geology, out water, out salt, out weightedBefore);
        double[] materials = new double[4];
        for (int k = 0; k < 4; k++) materials[k] = Sediment(s, k);
        var originalRock = (float[])s.rock.Clone();
        var originalWater = (float[])s.water.Clone();
        for (int i = 0; i < 200; i++) Move(s, 0.1f);
        double weightedAfter;
        s.MaterialIndices(out geology, out water, out salt, out weightedAfter);
        Check(Math.Abs(Solid(s) - solid) < Math.Abs(solid) * 0.00002, "Crust volume changed");
        Check(Math.Abs(weightedAfter - weightedBefore) < Math.Abs(weightedBefore) * 0.00002, "Area-weighted geological index changed");
        Check(Math.Abs(Sediment(s) - sediment) < sediment * 0.00002, "Sediment volume changed");
        for (int k = 0; k < 4; k++)
            Check(Math.Abs(Sediment(s, k) - materials[k]) < sediment * 0.00002, "Soil material changed");
        bool moved = false;
        for (int c = 0; c < s.M; c++)
        {
            Check(s.water[c] == originalWater[c], "Drift changed water");
            Check(s.sed[c] >= 0f && s.hard[c] >= 0f && s.hard[c] <= 1.0001f, "Invalid crust state");
            Check(!float.IsNaN(s.rock[c]) && !float.IsInfinity(s.rock[c]), "Invalid rock height");
            float mix = s.mix[c * 4] + s.mix[c * 4 + 1] + s.mix[c * 4 + 2] + s.mix[c * 4 + 3];
            if (s.sed[c] > 0.0001f) Check(Math.Abs(mix - 1f) < 0.0001f, "Invalid soil composition");
            if (Math.Abs(s.rock[c] - originalRock[c]) > 0.1f) moved = true;
        }
        Check(moved, "Crust did not move");
    }

    // La même divergence doit emporter la même roche, même si on relève le plafond des sommets.
    static void OceanFloorTransport()
    {
        var normal = MakePlanet();
        var higher = MakePlanet();
        higher.MaxHeight *= 1.25f;
        const float floor = -100f;
        foreach (var s in new[] { normal, higher })
        {
            var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
            rates[1] = 0f;
            for (int c = 0; c < s.M; c++)
            {
                s.plate[c] = (byte)(s.G.Dir[c].z < 0f ? 1 : 0);
                s.rock[c] = floor;
                s.sed[c] = s.magmaInflation[c] = 0f;
            }
            Move(s, 0.5f);
        }
        float lowest = floor;
        for (int c = 0; c < normal.M; c++)
        {
            lowest = Mathf.Min(lowest, normal.Ground(c));
            Check(Mathf.Abs(normal.Ground(c) - higher.Ground(c)) < 0.0001f,
                "Mountain height limit affected ocean floor transport");
        }
        Check(lowest < floor - 0.1f, "Ocean floor did not move at the plate boundary");
    }

    static void TrenchTransport()
    {
        var s = MakePlanet();
        const float floor = -110f;
        int source = s.G.CellIndex(0, 8, 8);
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = floor;
            s.sed[c] = s.magmaInflation[c] = 0f;
        }
        s.rock[source] += 0.1f;
        s.sed[source] = 2f;
        double solid = Solid(s), sediment = Sediment(s);
        Move(s, 0.5f);
        Check(Mathf.Abs(s.rock[source] - floor) < 0.0001f, "Rock export crossed or missed the trench floor");
        Check(s.sed[source] < 2f, "Trench floor blocked sediment transport");
        Check(Math.Abs(Sediment(s) - sediment) < sediment * 0.00002, "Trench lost sediment");
        Check(Math.Abs(Solid(s) - solid) < s.G.Area[source] * 0.0001, "Trench lost rock");
    }

    static void FaceAndPlateBoundary()
    {
        var s = MakePlanet();
        int c = -1, k = -1;
        for (int i = 0; i < s.M && c < 0; i++)
            for (int edge = 0; edge < 4; edge++)
            {
                int n = s.G.Nbr[i * 4 + edge];
                if (n >= 0 && i / (s.G.N * s.G.N) != n / (s.G.N * s.G.N) &&
                    Vector3.Dot(Vector3.up, s.G.EdgeFlux[i * 4 + edge]) > 0.001f)
                { c = i; k = edge; break; }
            }
        Check(c >= 0, "No outgoing cube-face boundary");
        int destination = s.G.Nbr[c * 4 + k];
        Array.Clear(s.sed, 0, s.M);
        s.sed[c] = 10f;
        double before = Sediment(s);
        Move(s, 1f);
        Check(s.sed[destination] > 0f, "Sediment did not cross cube face");
        Check(Math.Abs(Sediment(s) - before) < before * 0.00001, "Cross-face sediment volume changed");

        s = MakePlanet();
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        axes[1] = axes[0]; rates[1] = rates[0];
        Array.Clear(s.sed, 0, s.M);
        for (int i = 0; i < s.M; i++) { s.rock[i] = 20f; s.magmaInflation[i] = 0f; }
        s.sed[c] = 10f;
        s.plate[destination] = 1;
        before = Sediment(s);
        Move(s, 1f);
        Check(s.sed[destination] > 0f, "Moving crust was blocked by the plate boundary");
        Check(Math.Abs(Sediment(s) - before) < before * 0.00001, "Boundary transport changed sediment volume");
    }

    static void OldMountainRelaxation()
    {
        var s = MakePlanet();
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0f;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        int peak = s.G.CellIndex(0, 8, 8);
        int neighbor = s.G.Nbr[peak * 4 + 1];
        s.rock[peak] = 120f;
        double before = Solid(s);
        for (int i = 0; i < 4000; i++) Move(s, 0.05f);
        Check(s.Ground(peak) < 80f && s.Ground(neighbor) > 25f,
            "An old steep mountain did not spread beyond an inactive fault");
        float maxSlope = 0f;
        for (int c = 0; c < s.M; c++)
            for (int k = 0; k < 4; k++)
            {
                int edge = c * 4 + k, n = s.G.Nbr[edge];
                if (n >= 0) maxSlope = Mathf.Max(maxSlope, Mathf.Abs(s.Ground(c) - s.Ground(n)) / s.G.Dist[edge]);
            }
        Debug.Log($"OLD MOUNTAIN maxSlope={maxSlope:F2}");
        Check(maxSlope < 1.3f, "An old mountain retained excessively steep slopes");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Mountain spreading changed crust volume");
    }

    static void ExtremeCliffRelaxation()
    {
        var s = MakePlanet();
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0f;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        int peak = s.G.CellIndex(0, 8, 8);
        s.rock[peak] = 120f;
        double before = Solid(s);
        Move(s, 0.05f);
        Check(s.Ground(peak) < 80f, "Extreme cliff did not relax promptly");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.000002, "Cliff collapse changed crust volume");
    }

    static void MountainDrift()
    {
        var s = MakePlanet();
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        float cellAngle = Mathf.PI * 0.5f / s.G.N;
        rates[0] = cellAngle * 0.008f;
        Vector3 center = s.G.Dir[s.G.CellIndex(0, 8, 8)];
        for (int c = 0; c < s.M; c++)
        {
            float distance = Vector3.Angle(center, s.G.Dir[c]) * Mathf.Deg2Rad / cellAngle;
            s.rock[c] = 20f + 25f * Mathf.Exp(-distance * distance / 8f);
            s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        double before = Solid(s);
        for (int i = 0; i < 1400; i++) Move(s, 0.5f);
        Vector3 centroid = Vector3.zero;
        float peak = 0f;
        for (int c = 0; c < s.M; c++)
        {
            float height = Mathf.Max(0f, s.Ground(c) - 20f);
            centroid += s.G.Dir[c] * (height * s.G.Area[c]);
            peak = Mathf.Max(peak, height);
        }
        Vector3 expected = Quaternion.AngleAxis(rates[0] * 700f * Mathf.Rad2Deg, Vector3.up) * center;
        float error = Vector3.Angle(centroid, expected) * Mathf.Deg2Rad / cellAngle;
        Debug.Log($"MOUNTAIN DRIFT errorCells={error:F2} remainingPeak={peak:F2}");
        Check(error < 1.25f && peak > 4f, "Mountain did not remain visible while moving with its plate");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Mountain drift changed crust volume");
    }

    static void PlateLifecycle()
    {
        var s = MakePlanet();
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        for (int c = 0; c < s.M; c++)
        {
            s.plate[c] = (byte)(c / (s.G.N * s.G.N) % 3);
            s.rift[c] = 0f;
        }
        for (int p = 0; p < 3; p++) { axes[p] = Vector3.up; rates[p] = 0.0003f; }
        s.MigrateActivePlates();
        var active = (bool[])typeof(PlanetSim).GetField("activePlates", Private).GetValue(s);
        var evolve = typeof(PlanetSim).GetMethod("EvolvePlateBoundaries", Private);
        evolve.Invoke(s, new object[] { 1 });
        int count = 0;
        foreach (bool value in active) if (value) count++;
        Check(count == 2, "Adjacent plates moving together did not merge");
        typeof(PlanetSim).GetMethod("AssignPlates", Private).Invoke(s, null);
        for (int c = 0; c < s.M; c++)
        {
            Check(active[s.plate[c]], "A merged plate reappeared");
            s.rift[c] = 1f;
        }
        evolve.Invoke(s, new object[] { 2 });
        count = 0;
        foreach (bool value in active) if (value) count++;
        Check(count == 3, "An extended plate did not split");
        typeof(PlanetSim).GetMethod("AssignPlates", Private).Invoke(s, null);
        int[] sizes = new int[PlanetSim.PlateCount];
        foreach (byte p in s.plate) sizes[p]++;
        int populated = 0;
        for (int p = 0; p < sizes.Length; p++) if (active[p] && sizes[p] > 0) populated++;
        Check(populated == 3, "New plate did not acquire territory");
    }

    static void PlateSaveCompatibility()
    {
        var s = MakePlanet();
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        var accumulated = (float[])typeof(PlanetSim).GetField("acc", Private).GetValue(s);
        rates[0] = 0.0004f; accumulated[0] = 0.01f;
        s.MigratePlateDriftSpeed();
        Check(Mathf.Abs(rates[0] - 0.0008f) < 1e-8f && accumulated[0] == 0.01f,
            "Legacy plate speed migration changed the accumulated displacement");
        float speed = s.plateSpeed;
        s.MigrateVisiblePlateDrift();
        Check(Mathf.Abs(rates[0] - 0.0032f) < 1e-8f && Mathf.Abs(s.plateSpeed - speed * 4f) < 1e-7f && accumulated[0] == 0.01f,
            "Visible drift migration did not preserve accumulated displacement");
        s.MigrateActivePlates();
        var save = typeof(PlanetSim).Assembly.GetType("LivingPlanet.PlanetSave");
        var fields = (FieldInfo[])save.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { typeof(PlanetSim) });
        var writeValue = save.GetMethod("WriteValue", BindingFlags.Static | BindingFlags.NonPublic);
        var readObject = save.GetMethod("ReadObject", BindingFlags.Static | BindingFlags.Public);
        for (int legacy = 0; legacy <= 1; legacy++)
        {
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
                {
                    writer.Write(fields.Length - legacy);
                    foreach (var field in fields)
                    {
                        if (legacy == 1 && field.Name == "activePlates") continue;
                        writer.Write(field.Name);
                        writeValue.Invoke(null, new object[] { writer, field.FieldType, field.GetValue(s) });
                    }
                }
                stream.Position = 0;
                var loaded = new PlanetSim(s.G);
                using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, true))
                    readObject.Invoke(null, new object[] { reader, loaded, s.M * 8 + 1024,
                        legacy == 1 ? new[] { "activePlates" } : null, null });
                if (legacy == 1) loaded.MigrateActivePlates();
                var active = (bool[])typeof(PlanetSim).GetField("activePlates", Private).GetValue(loaded);
                Check(active[0] && !active[1], "Active plate state was not restored or migrated");
                typeof(PlanetSim).GetMethod("AssignPlates", Private).Invoke(loaded, null);
                foreach (byte p in loaded.plate) Check(p == 0, "Inactive plate reappeared after loading");
            }
        }
    }

    static void MantleTransport()
    {
        var s = MakePlanet();
        for (int c = 0; c < s.M; c++)
        {
            s.conv[c] = 0.8f;
            s.rift[c] = 0.3f;
            s.magma[c] = (c % 5) * 0.2f;
        }
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        var move = typeof(PlanetSim).GetMethod("StepMagma", Private);
        for (int i = 0; i < 20; i++) move.Invoke(s, new object[] { 1f });
        s.MaterialIndices(out geology, out water, out salt, out after);
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.000002, "Magma transport changed area-weighted volume");
    }

    static void CompressionRelief()
    {
        var s = MakePlanet();
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0f;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 1f; s.magmaInflation[c] = 0f;
            s.conv[c] = 0.8f; s.rift[c] = 0f;
        }
        int peak = s.G.CellIndex(0, 8, 8);
        int neighbor = s.G.Nbr[peak * 4 + 1];
        s.rock[peak] = 100f;
        double before = Solid(s);
        for (int i = 0; i < 200; i++) Move(s, 0.1f);
        Check(s.rock[peak] < 65f && s.Ground(neighbor) > 25f, "Compression did not broaden the peak");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Compression changed crust volume");

    }

    static void PlateShortening()
    {
        var compressed = MakePlanet();
        var neutral = MakePlanet();
        var divergent = MakePlanet();
        var ratesA = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(compressed);
        var ratesB = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(neutral);
        var ratesC = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(divergent);
        ratesA[0] = ratesB[0] = ratesC[0] = Mathf.PI * 0.5f / compressed.G.N * 0.016f;
        for (int c = 0; c < compressed.M; c++)
        {
            compressed.rock[c] = neutral.rock[c] = 20f;
            compressed.sed[c] = neutral.sed[c] = 0f;
            compressed.magmaInflation[c] = neutral.magmaInflation[c] = 0f;
            divergent.rock[c] = 20f; divergent.sed[c] = 0f; divergent.magmaInflation[c] = 0f;
            divergent.rift[c] = 1f;
        }
        for (int j = 0; j < compressed.G.N; j++)
            for (int i = 0; i < compressed.G.N; i++)
            {
                int c = compressed.G.CellIndex(0, i, j);
                compressed.conv[c] = divergent.conv[c] = 0.8f * Mathf.Exp(-Mathf.Abs(i - 8) * 0.45f);
            }
        double before = Solid(compressed);
        for (int i = 0; i < 300; i++) { Move(compressed, 0.5f); Move(neutral, 0.5f); Move(divergent, 0.5f); }
        float shoulder = 0f, interior = 0f;
        for (int j = 4; j < 12; j++)
        {
            int a = compressed.G.CellIndex(0, 6, j), b = compressed.G.CellIndex(0, 3, j);
            shoulder += compressed.Ground(a) - neutral.Ground(a);
            interior += compressed.Ground(b) - neutral.Ground(b);
        }
        shoulder /= 8f; interior /= 8f;
        Debug.Log($"PLATE SHORTENING shoulder={shoulder:F2} interior={interior:F2}");
        Check(shoulder > 2f && interior < -1f, "Convergence did not compress the plate into a broad shoulder");
        Check(Math.Abs(Solid(compressed) - before) < Math.Abs(before) * 0.00002, "Plate shortening changed crust volume");
        for (int c = 0; c < neutral.M; c++)
            Check(Math.Abs(divergent.Ground(c) - neutral.Ground(c)) < 0.001f, "Rift produced compressive plate shortening");
    }

    static void MountainForelandCompression()
    {
        var compressed = MakePlanet();
        var weaker = MakePlanet();
        var neutral = MakePlanet();
        var ratesA = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(compressed);
        var ratesW = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(weaker);
        var ratesB = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(neutral);
        ratesA[0] = ratesW[0] = ratesB[0] = Mathf.PI * 0.5f / compressed.G.N * 0.016f;
        for (int c = 0; c < compressed.M; c++)
        {
            compressed.rock[c] = weaker.rock[c] = neutral.rock[c] = 30f;
            compressed.sed[c] = weaker.sed[c] = neutral.sed[c] = 0f;
            compressed.magmaInflation[c] = weaker.magmaInflation[c] = neutral.magmaInflation[c] = 0f;
        }
        for (int j = 0; j < compressed.G.N; j++)
            for (int i = 0; i < compressed.G.N; i++)
            {
                int c = compressed.G.CellIndex(0, i, j);
                compressed.rock[c] = weaker.rock[c] = neutral.rock[c] = 30f + 25f * Mathf.Exp(-0.5f * (i - 8) * (i - 8));
                if (i == 8) { compressed.conv[c] = 0.8f; weaker.conv[c] = 0.4f; }
            }
        double before = Solid(compressed);
        for (int i = 0; i < 300; i++) { Move(compressed, 0.5f); Move(weaker, 0.5f); Move(neutral, 0.5f); }
        float[] profile = new float[4];
        float weakShoulder = 0f;
        for (int j = 4; j < 12; j++)
            for (int i = 4; i <= 7; i++)
            {
                int c = compressed.G.CellIndex(0, i, j);
                profile[i - 4] += (compressed.Ground(c) - neutral.Ground(c)) / 8f;
                if (i == 6) weakShoulder += (weaker.Ground(c) - neutral.Ground(c)) / 8f;
            }
        Debug.Log($"FORELAND COMPRESSION profile={profile[0]:F2},{profile[1]:F2},{profile[2]:F2},{profile[3]:F2} weaker={weakShoulder:F2}");
        Check(profile[1] > 1f && profile[2] > 1f,
            "Collision did not raise a broad mountain belt inside the plate");
        Check(profile[2] > weakShoulder + 0.5f, "Stronger convergence did not raise the foreland more");
        Check(Math.Abs(Solid(compressed) - before) < Math.Abs(before) * 0.00002,
            "Foreland compression changed crust volume");
    }

    // Deux fonds identiques, avec ou sans dorsale. Le réservoir ne peut remplacer que la roche
    // exportée localement, sans dépasser le niveau du plancher neuf ni puiser dans les cellules voisines.
    static void RiftSupply()
    {
        foreach (float supply in new[] { 0.1f, 80f })
        {
            var active = MakePlanet();
            var closed = MakePlanet();
            int vent = active.G.CellIndex(0, 8, 8);
            foreach (var s in new[] { active, closed })
            {
                for (int c = 0; c < s.M; c++)
                {
                    s.rock[c] = s.riftCrust - 2f;
                    s.sed[c] = s.magmaInflation[c] = 0f;
                }
                s.rock[vent] = s.riftCrust;
                s.mantleSolid[vent] = supply;
            }
            active.rift[vent] = 1f;
            double before = SolidWithMantle(active);
            Move(closed, 0.5f);
            Move(active, 0.5f);
            float exported = closed.riftCrust - closed.Ground(vent);
            float drawn = supply - active.mantleSolid[vent];
            Check(exported > 0.1f && Mathf.Abs(drawn - Mathf.Min(exported, supply)) < 0.0001f,
                "Rift failed to respect the exported volume or available mantle");
            Check(Mathf.Abs(active.Ground(vent) - closed.Ground(vent) - drawn) < 0.0001f,
                "Rift did not deposit the rock taken from its mantle");
            for (int c = 0; c < active.M; c++)
                if (c != vent) Check(active.mantleSolid[c] == closed.mantleSolid[c], "Off-rift mantle draw");
            Check(Math.Abs(SolidWithMantle(active) - before) < Math.Abs(before) * 0.00002,
                "Rift changed total rock volume");
        }
    }

    static void ComputedCollisionForeland()
    {
        var collision = MakePlanet();
        var neutral = MakePlanet();
        var axesA = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(collision);
        var axesB = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(neutral);
        var ratesA = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(collision);
        var ratesB = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(neutral);
        axesA[0] = axesB[0] = Vector3.up;
        axesA[1] = axesB[1] = -Vector3.up;
        ratesA[0] = ratesA[1] = ratesB[0] = ratesB[1] = Mathf.PI * 0.5f / collision.G.N * 0.016f;
        typeof(PlanetSim).GetField("speedNorm", Private).SetValue(collision, 0.5f / ratesA[0]);
        for (int c = 0; c < collision.M; c++)
        {
            collision.plate[c] = neutral.plate[c] = (byte)(collision.G.Dir[c].z < 0f ? 1 : 0);
            collision.rock[c] = neutral.rock[c] = 30f;
            collision.sed[c] = neutral.sed[c] = 0f;
            collision.magmaInflation[c] = neutral.magmaInflation[c] = 0f;
        }
        typeof(PlanetSim).GetMethod("ComputeActivity", Private).Invoke(collision, null);
        int boundary = collision.G.CellIndex(0, 7, 8);
        Check(collision.conv[boundary] > 0.1f, "Test did not construct converging plates");
        double before = Solid(neutral);
        MoveWithMantle(collision, 60, 0.5f, false);
        for (int i = 0; i < 60; i++) Move(neutral, 0.5f);
        float rise = 0f;
        for (int j = 4; j < 12; j++)
        {
            int c = collision.G.CellIndex(0, 5, j);
            rise += (collision.Ground(c) - neutral.Ground(c)) / 8f;
        }
        Debug.Log($"COMPUTED COLLISION foreland={rise:F2}");
        Check(rise > 1f, "A computed plate collision did not raise its foreland");
        Check(Math.Abs(Solid(neutral) - before) < Math.Abs(before) * 0.00002,
            "Transport without spreading changed crust volume");
    }

    public static void RunVolcanoRegressions()
    {
        VolcanoDome();
        VolcanoFlankAndPyroclastic();
        VolcanicFootprint();
        Debug.Log("VOLCANO VALIDATION PASSED");
    }

    static void VolcanoDome()
    {
        var s = MakePlanet();
        s.tectonics = false;
        Array.Clear(s.magma, 0, s.M);
        for (int c = 0; c < s.M; c++) { s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f; }
        int center = s.G.CellIndex(0, 8, 8);
        s.magma[center] = 1f;
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        s.StartVolcano(center, 0.8f);
        Check(s.volcanoes.Count == 1 && s.volcanoes[0].age < 0, "Volcano did not start with a swelling phase");
        int swell = -s.volcanoes[0].age;
        var step = typeof(PlanetSim).GetMethod("StepVolcanoes", Private);
        float maxInflation = 0f, solidStart = s.rock[center] - s.magmaInflation[center];
        int retreats = 0; bool low = false;
        for (int i = 0; i < swell - 1; i++)
        {
            step.Invoke(s, null);
            float inflation = s.magmaInflation[center];
            maxInflation = Mathf.Max(maxInflation, inflation);
            if (inflation < maxInflation * 0.5f && !low) { low = true; retreats++; }
            else if (inflation > maxInflation * 0.8f) low = false;
        }
        float built = s.rock[center] - s.magmaInflation[center] - solidStart;
        Debug.Log("VOLCANO SWELL ticks=" + swell + " retreats=" + retreats + " built=" + built);
        Check(retreats >= 1, "Magma rose only once before bursting");
        Check(built > s.G.CellSize, "Repeated magma rises built no permanent relief: " + built);
        var swellTicks = typeof(PlanetSim).GetMethod("SwellTicks", BindingFlags.Static | BindingFlags.NonPublic);
        int shortest = int.MaxValue, longest = 0;
        for (int c = 0; c < 60; c++)
        {
            int t = (int)swellTicks.Invoke(null, new object[] { c, 0.5f });
            shortest = Math.Min(shortest, t); longest = Math.Max(longest, t);
        }
        Check(shortest < 400 && longest > 3000, "Magma rise durations are not varied: " + shortest + ".." + longest);
        float dome = s.Ground(center) - 20f;
        s.MaterialIndices(out geology, out water, out salt, out after);
        Debug.Log("VOLCANO DOME height=" + dome + " cell=" + s.G.CellSize);
        Check(dome > s.G.CellSize * 0.8f, "Rising magma did not build a dome: " + dome);
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Dome changed geological volume");
        Check(s.volcanoes[0].age < 0, "Volcano erupted before its dome burst");
        for (int i = 0; i < 60; i++) step.Invoke(s, null);
        float ring = 0f;
        for (int c = 0; c < s.M; c++)
        {
            float d = Vector3.Angle(s.G.Dir[center], s.G.Dir[c]) * Mathf.Deg2Rad * s.G.Radius / s.G.CellSize;
            if (d > 2f && d < 6f) ring = Mathf.Max(ring, s.Ground(c) - 20f);
        }
        float crater = s.Ground(center) - 20f;
        Debug.Log("VOLCANO CRATER center=" + crater + " rim=" + ring);
        Check(ring > crater + 1f, "The burst dome left no crater: rim " + ring + " centre " + crater);
        s.MaterialIndices(out geology, out water, out salt, out after);
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Dome burst changed geological volume");
    }

    static void VolcanoFlankAndPyroclastic()
    {
        var s = MakePlanet();
        s.tectonics = false;
        Array.Clear(s.magma, 0, s.M);
        int center = s.G.CellIndex(0, 8, 8);
        for (int c = 0; c < s.M; c++)
        {
            float d = Vector3.Angle(s.G.Dir[center], s.G.Dir[c]) * Mathf.Deg2Rad * s.G.Radius / s.G.CellSize;
            s.rock[c] = 20f + 60f * Mathf.Max(0f, 1f - d / 7f); s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        float peakBefore = s.Ground(center);
        var flank = typeof(PlanetSim).GetMethod("FlankCollapse", Private);
        bool done = false;
        for (int attempt = 0; attempt < 20 && !done; attempt++) done = (bool)flank.Invoke(s, new object[] { center, 0.9f });
        Check(done, "A big volcanic cone never lost a flank");
        Check(s.Ground(center) < peakBefore - 1f, "Flank collapse left the summit untouched");
        Debug.Log("VOLCANO FLANK summit " + peakBefore + " -> " + s.Ground(center));
        s.MaterialIndices(out geology, out water, out salt, out after);
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Flank collapse changed geological volume");
        double ashBefore = after;
        s.rock[center] -= 40f;
        typeof(PlanetSim).GetMethod("PyroclasticFlows", Private).Invoke(s, new object[] { center, 40f * s.G.Area[center], Vector3.zero });
        s.MaterialIndices(out geology, out water, out salt, out after);
        Debug.Log("VOLCANO PYRO diff=" + (after - ashBefore) + " total=" + ashBefore);
        Check(Math.Abs(after - ashBefore) < Math.Abs(ashBefore) * 0.00002, "Pyroclastic flows changed geological volume");
    }

    static void VolcanicFootprint()
    {
        var s = MakePlanet();
        s.tectonics = false;
        Array.Clear(s.magma, 0, s.M);
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        int center = s.G.CellIndex(0, 8, 8);
        s.magma[center] = 1f;
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        s.StartVolcano(center, 0.2f);
        var step = typeof(PlanetSim).GetMethod("StepVolcanoes", Private);
        for (int i = 0; i < 80000 && s.volcanoes.Count > 0 && s.volcanoes[0].age < 0; i++) step.Invoke(s, null);
        var baseline = new float[s.M];
        for (int c = 0; c < s.M; c++) baseline[c] = s.Ground(c);
        for (int i = 0; i < 80000 && s.volcanoes.Count > 0; i++) step.Invoke(s, null);
        s.MaterialIndices(out geology, out water, out salt, out after);
        int footprint = 0, distant = 0;
        double left = 0d, right = 0d, lower = 0d, upper = 0d;
        for (int c = 0; c < s.M; c++)
        {
            if (s.Ground(c) <= baseline[c] + 0.0001f) continue;
            footprint++;
            float distance = Vector3.Angle(s.G.Dir[center], s.G.Dir[c]) * Mathf.Deg2Rad * s.G.Radius / s.G.CellSize;
            if (distance > 2f) distant++;
        }
        for (int j = 4; j <= 12; j++)
            for (int i = 4; i <= 12; i++)
            {
                int c = s.G.CellIndex(0, i, j);
                double volume = Mathf.Max(0f, s.Ground(c) - baseline[c]) * s.G.Area[c];
                if (i < 8) left += volume; else if (i > 8) right += volume;
                if (j < 8) lower += volume; else if (j > 8) upper += volume;
            }
        Debug.Log($"VOLCANIC FOOTPRINT cells={footprint} distant={distant} summit={s.Ground(center) - baseline[center]:F3} asymmetry={Math.Abs(left - right):F3},{Math.Abs(lower - upper):F3}");
        Check(footprint >= 20 && distant >= 8, "Volcanic deposits remained concentrated in a narrow cone");
        Check(Math.Abs(left - right) + Math.Abs(lower - upper) > (left + right + lower + upper) * 0.05,
            "Volcanic footprint is too symmetrical");
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Volcanic footprint changed geological volume");
    }

    static void VolcanicFaceBoundary()
    {
        var s = MakePlanet();
        int center = s.G.CellIndex(0, 0, 8);
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        double before = Solid(s);
        typeof(PlanetSim).GetMethod("DepositVolcanicEdifice", Private).Invoke(s, new object[] { center, 20f, 0.5f, 1f });
        double expected = 20d * s.G.Area[center];
        Check(Math.Abs(Solid(s) - before - expected) < expected * 0.00002, "Volcanic deposit changed volume across cube faces");
        int otherFace = 0;
        for (int c = s.G.N * s.G.N; c < s.M; c++)
            if (s.rock[c] > 20.0001f) otherFace++;
        Check(otherFace > 0, "Volcanic footprint did not cross the cube-face boundary");
    }

    static void VolcanicFlanks()
    {
        var weight = typeof(PlanetSim).GetMethod("VolcanicFootprintWeight", BindingFlags.Static | BindingFlags.NonPublic);
        float low = float.MaxValue, high = 0f;
        const float radius = 4f;
        for (int i = 0; i < 72; i++)
        {
            float angle = i * Mathf.PI * 2f / 72f;
            float x = 1.2f * Mathf.Cos(angle), y = 0.8f * Mathf.Sin(angle);
            float distance = radius * 0.5f * Mathf.Sqrt(x * x + y * y);
            Vector3 direction = new Vector3(x, y, 1f).normalized;
            float w = (float)weight.Invoke(null, new object[] { direction, Vector3.right, Vector3.up, distance, radius, 0f });
            low = Mathf.Min(low, w); high = Mathf.Max(high, w);
        }
        Debug.Log($"VOLCANIC FLANKS low={low:F3} high={high:F3}");
        Check(high > low * 3f, "Volcanic flanks lack distinct ridges and valleys");
    }

    static void HotspotAndPlateDrift()
    {
        var s = MakePlanet();
        int center = s.G.CellIndex(0, 8, 8);
        Array.Clear(s.plumeInf, 0, s.M);
        Array.Clear(s.magma, 0, s.M);
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        s.plumeInf[center] = 1f;
        s.magma[center] = 1f;
        var find = typeof(PlanetSim).GetMethod("FindHotspotEruption", Private);
        Check((int)find.Invoke(s, new object[] { new System.Random(5) }) == center,
            "An isolated charged hotspot was not selected for an eruption");
        var deposit = typeof(PlanetSim).GetMethod("DepositVolcanicEdifice", Private);
        deposit.Invoke(s, new object[] { center, 20f, 0.2f, 1f });
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = Mathf.PI * 0.5f / s.G.N * 0.008f;
        double before = Solid(s);
        Vector3 start = s.G.Dir[center];
        for (int i = 0; i < 1000; i++) Move(s, 0.5f);
        Vector3 centroid = Vector3.zero;
        for (int c = 0; c < s.M; c++)
            centroid += s.G.Dir[c] * (Mathf.Max(0f, s.Ground(c) - 20f) * s.G.Area[c]);
        float drift = Vector3.Angle(start, centroid) * Mathf.Deg2Rad / (Mathf.PI * 0.5f / s.G.N);
        Check(drift > 2f, "Volcanic edifice did not drift with the plate");
        Check(s.plumeInf[center] == 1f && (int)find.Invoke(s, new object[] { new System.Random(5) }) == center,
            "Hotspot moved with the plate");
        float oldHeight = s.Ground(center);
        deposit.Invoke(s, new object[] { center, 20f, 0.2f, 1f });
        Check(s.Ground(center) > oldHeight, "A stationary hotspot could not build a new edifice");
        Check(Math.Abs(before - (Solid(s) - 20d * s.G.Area[center])) < Math.Abs(before) * 0.00002,
            "Drift and renewed hotspot deposit changed crust volume");
        double crustBeforeEruption = Solid(s);
        s.MaybeRandomEruption(new ZeroRandom());
        Check(s.volcanoes.Count == 1 && s.volcanoes[0].cell == center, "Automatic eruption missed the charged hotspot");
        var step = typeof(PlanetSim).GetMethod("StepVolcanoes", Private);
        for (int i = 0; i < 80000 && s.volcanoes.Count > 0; i++) step.Invoke(s, null);
        Check(Solid(s) > crustBeforeEruption + 0.05d * s.G.Area[center], "Hotspot eruption did not add volcanic crust");
        Debug.Log($"HOTSPOT DRIFT cells={drift:F2}");
    }

    static void MagmaWithoutPlates()
    {
        var s = new PlanetSim(new PlanetGrid(16, 75f));
        s.tectonics = false;
        s.ApplyAge(4.5f);
        s.Generate(123);
        int center = s.G.CellIndex(0, 8, 8);
        float initialPlume = 0f;
        for (int c = 0; c < s.M; c++) initialPlume = Mathf.Max(initialPlume, s.plumeInf[c]);
        Check(initialPlume > 0f, "Hotspots were not initialized without plates");
        Array.Clear(s.plumeInf, 0, s.M);
        Array.Clear(s.magma, 0, s.M);
        s.plumeInf[center] = 1f;
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        for (int i = 0; i < 80; i++) s.StepTectonics();
        s.MaterialIndices(out geology, out water, out salt, out after);
        Check(s.magma[center] > 0.005f, "Hotspot magma did not recharge without plates");
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.000002, "Independent magma changed geological volume");
    }

    static void DistributedEarthquakes()
    {
        var s = MakePlanet();
        int source = s.G.CellIndex(0, 0, 8);
        var pick = typeof(PlanetSim).GetMethod("PickQuakeEpicenter", Private);
        var random = new System.Random(123);
        int displaced = 0, otherFace = 0;
        for (int i = 0; i < 300; i++)
        {
            int c = (int)pick.Invoke(s, new object[] { source, random });
            float distance = Vector3.Angle(s.G.Dir[source], s.G.Dir[c]) * Mathf.Deg2Rad * s.G.Radius / s.G.CellSize;
            Check(distance <= 2.001f, "Earthquake epicenter was too far from the stressed zone");
            if (c != source) displaced++;
            if (c / (s.G.N * s.G.N) != source / (s.G.N * s.G.N)) otherFace++;
        }
        Check(displaced > 150 && otherFace > 0, "Earthquakes remained fixed on the fault or failed to cross faces");

        int neighbor = s.G.Nbr[source * 4 + 1];
        s.plate[neighbor] = 1;
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        Vector3 direction = (s.G.Dir[neighbor] - s.G.Dir[source]).normalized;
        Vector3 along = Vector3.Cross(s.G.Dir[source], direction).normalized;
        axes[0] = Vector3.Cross(s.G.Dir[source], along).normalized;
        axes[1] = -axes[0]; rates[0] = rates[1] = 0.03f;
        Check(s.PlateBoundary(source, neighbor, out float strength) == PlanetSim.BoundaryKind.Transform && strength > 0f,
            "Test did not construct a transform boundary");
        Array.Clear(s.stress, 0, s.M);
        typeof(PlanetSim).GetMethod("AccumulateStress", Private).Invoke(s, new object[] { 150f });
        Check(s.stress[source] > 0f, "Transform boundary did not accumulate seismic stress");
    }

    static void EarthquakeRelief()
    {
        var s = MakePlanet();
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 0f; s.conv[c] = 0.8f;
            s.rift[c] = 0f; s.magmaInflation[c] = 0f;
        }
        int center = s.G.CellIndex(0, 8, 8);
        double geology, water, salt, before, after;
        s.MaterialIndices(out geology, out water, out salt, out before);
        s.Quake(center, 7.5f, new System.Random(42));
        s.MaterialIndices(out geology, out water, out salt, out after);
        int raised = 0, lowered = 0;
        float largestStep = 0f;
        for (int c = 0; c < s.M; c++)
        {
            if (s.rock[c] > 20.001f) raised++;
            if (s.rock[c] < 19.999f) lowered++;
            for (int k = 0; k < 4; k++)
            {
                int n = s.G.Nbr[c * 4 + k];
                if (n >= 0) largestStep = Mathf.Max(largestStep, Mathf.Abs(s.rock[c] - s.rock[n]));
            }
        }
        // Le séisme soulève un bloc, affaisse l'autre et ouvre une cassure nette sur la trace de la faille
        // (voir Quake) : le relief doit rester large, et la marche la plus haute ne doit pas dépasser la
        // profondeur de cette cassure, soit 0,22 par point de magnitude au-dessus de 3,5.
        float deepestCrack = 0.22f * (7.5f - 3.5f);
        Check(raised > 20 && lowered > 20 && largestStep <= deepestCrack,
            "Earthquake relief is not broad, or its fault scarp is too sharp: " + raised + " " + lowered + " " + largestStep);
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.000002, "Earthquake changed geological volume");
    }

    static void CollisionRelief()
    {
        var s = MakePlanet();
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0.0003f;
        axes[1] = -Vector3.up; rates[1] = rates[0];
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 1f; s.magmaInflation[c] = 0f;
            s.conv[c] = 0.8f; s.rift[c] = 0f;
        }
        for (int j = 0; j < s.G.N; j++)
            for (int i = 8; i < s.G.N; i++)
                s.plate[s.G.CellIndex(0, i, j)] = 1;
        double before = Solid(s);
        for (int i = 0; i < 2000; i++) Move(s, 0.5f);
        float leftPeak = s.Ground(s.G.CellIndex(0, 7, 8));
        float rightPeak = s.Ground(s.G.CellIndex(0, 8, 8));
        float leftValley = s.Ground(s.G.CellIndex(0, 4, 8));
        float rightValley = s.Ground(s.G.CellIndex(0, 11, 8));
        float leftShoulder = s.Ground(s.G.CellIndex(0, 6, 8));
        float rightShoulder = s.Ground(s.G.CellIndex(0, 9, 8));
        Debug.Log($"COLLISION RELIEF peaks={leftPeak:F2},{rightPeak:F2} valleys={leftValley:F2},{rightValley:F2} shoulders={leftShoulder:F2},{rightShoulder:F2}");
        Check(leftPeak > leftValley + 1f && rightPeak > rightValley + 1f, "Collision did not form ridges and lower valleys");
        Check(leftShoulder > leftValley + 1f && rightShoulder > rightValley + 1f, "Collision ridges are too narrow");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Collision changed crust volume");
    }

    static void ValleyBetweenCollisions()
    {
        var s = MakePlanet();
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0f;
        axes[1] = Vector3.up; rates[1] = 0.0003f;
        axes[2] = -Vector3.up; rates[2] = 0.0003f;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 20f; s.sed[c] = 1f; s.magmaInflation[c] = 0f;
            s.conv[c] = 0.8f; s.rift[c] = 0f;
        }
        for (int j = 0; j < s.G.N; j++)
            for (int i = 0; i < s.G.N; i++)
                s.plate[s.G.CellIndex(0, i, j)] = (byte)(i < 5 ? 1 : (i >= 11 ? 2 : 0));
        double before = Solid(s);
        for (int i = 0; i < 2000; i++) Move(s, 0.5f);
        float left = s.Ground(s.G.CellIndex(0, 4, 8));
        float valley = s.Ground(s.G.CellIndex(0, 8, 8));
        float right = s.Ground(s.G.CellIndex(0, 11, 8));
        Debug.Log($"COLLISION VALLEY left={left:F2} valley={valley:F2} right={right:F2}");
        Check(left > valley + 1f && right > valley + 1f, "Converging plates did not form a valley between ridges");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Valley formation changed crust volume");
    }

    static void SubductionRelief(bool bothOcean)
    {
        var s = MakePlanet();
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0.0003f; axes[1] = -Vector3.up; rates[1] = rates[0];
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = -20f; s.sed[c] = 1f; s.magmaInflation[c] = 0f;
            s.conv[c] = 0.8f; s.rift[c] = 0f;
        }
        for (int j = 0; j < s.G.N; j++)
            for (int i = 8; i < s.G.N; i++)
            {
                int c = s.G.CellIndex(0, i, j);
                s.plate[c] = 1;
                if (!bothOcean) s.rock[c] = 20f;
            }
        int left = s.G.CellIndex(0, 7, 8), right = s.G.CellIndex(0, 8, 8);
        float leftBefore = s.Ground(left), rightBefore = s.Ground(right);
        double before = Solid(s);
        for (int i = 0; i < 2000; i++) Move(s, 0.5f);
        Check(s.Ground(left) > leftBefore + 1f && s.Ground(right) > rightBefore + 1f,
            "Subduction did not build ridges on both plates");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Subduction relief changed crust volume");
    }

    static void PlateDrift()
    {
        var s = new PlanetSim(new PlanetGrid(16, 75f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        var seeds = (Vector3[])typeof(PlanetSim).GetField("seeds", Private).GetValue(s);
        var original = (Vector3[])seeds.Clone();
        var originalPlate = (byte[])s.plate.Clone();
        for (int tick = 0; tick < 20 * PlanetSim.TicksPerYear; tick++)
        {
            s.StepTectonics();
            s.tick++;
        }
        float distance = 0f;
        for (int i = 0; i < seeds.Length; i++)
            distance += Vector3.Angle(original[i], seeds[i]) * Mathf.Deg2Rad / (Mathf.PI * 0.5f / s.G.N);
        Check(distance / seeds.Length > 0.1f, "Plate boundaries barely moved over twenty simulated years");
        int changed = 0;
        for (int c = 0; c < s.M; c++) if (s.plate[c] != originalPlate[c]) changed++;
        Check(changed > 0, "Plate assignments did not change as the plates drifted");
    }

    static void VisibleDriftOver170Years()
    {
        var s = new PlanetSim(new PlanetGrid(32, 600f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        var seeds = (Vector3[])typeof(PlanetSim).GetField("seeds", Private).GetValue(s);
        var initialSeeds = (Vector3[])seeds.Clone();
        int center = -1;
        float fastest = 0f;
        for (int c = 0; c < s.M; c++)
        {
            bool interior = true;
            for (int k = 0; k < 4 && interior; k++)
            {
                int n = c;
                for (int step = 0; step < 4; step++)
                {
                    n = s.G.Nbr[n * 4 + k];
                    if (n < 0 || s.plate[n] != s.plate[c]) { interior = false; break; }
                }
            }
            if (!interior) continue;
            int p = s.plate[c];
            float speed = Vector3.Cross(axes[p] * rates[p], s.G.Dir[c]).magnitude;
            if (speed > fastest) { fastest = speed; center = c; }
        }
        Check(center >= 0, "No plate interior found for visible drift test");
        Vector3 start = s.G.Dir[center];
        float cellAngle = Mathf.PI * 0.5f / s.G.N;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 30f; s.magmaInflation[c] = 0f;
            float distance = Vector3.Angle(start, s.G.Dir[c]) * Mathf.Deg2Rad / cellAngle;
            s.sed[c] = distance < 3f && s.plate[c] == s.plate[center] ? 4f * Mathf.Exp(-distance * distance / 4f) : 0f;
        }
        double before = Sediment(s);
        for (int tick = 0; tick < 170 * PlanetSim.TicksPerYear; tick++)
        {
            s.StepTectonics();
            s.tick++;
        }
        Vector3 centroid = Vector3.zero;
        for (int c = 0; c < s.M; c++) centroid += s.G.Dir[c] * (s.sed[c] * s.G.Area[c]);
        float cells = Vector3.Angle(start, centroid) * Mathf.Deg2Rad / cellAngle;
        float averagePlateDrift = 0f;
        for (int p = 0; p < seeds.Length; p++)
            averagePlateDrift += Vector3.Angle(initialSeeds[p], seeds[p]) * Mathf.Deg2Rad / cellAngle / seeds.Length;
        Debug.Log($"VISIBLE PLATE DRIFT years=170 cells={cells:F2} meanPlate={averagePlateDrift:F2}");
        Check(cells > 5f, "Plate terrain did not move visibly in 170 years");
        Check(averagePlateDrift > 3f, "Plate boundaries did not move sufficiently in 170 years");
        Check(Math.Abs(Sediment(s) - before) < before * 0.00005, "Visible plate drift changed sediment volume: " + before + " -> " + Sediment(s));
    }

    static void CollisionSpurs()
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        Array.Clear(s.plate, 0, s.M);
        Array.Clear(s.conv, 0, s.M);
        Array.Clear(s.rift, 0, s.M);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        rates[0] = 0f;
        s.plateSpeed = 0.016f;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 30f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        for (int j = 0; j < s.G.N; j++)
            for (int i = 0; i < s.G.N; i++)
                s.conv[s.G.CellIndex(0, i, j)] = 0.8f * Mathf.Exp(-Mathf.Abs(i - 32) * 0.45f);
        MoveWithMantle(s, 300, 0.5f, true);
        float[] near = new float[40], far = new float[40];
        float nearMean = 0f, farMean = 0f;
        for (int j = 12; j < 52; j++)
        {
            near[j - 12] = s.Ground(s.G.CellIndex(0, 30, j));
            far[j - 12] = s.Ground(s.G.CellIndex(0, 29, j));
            nearMean += near[j - 12] / 40f;
            farMean += far[j - 12] / 40f;
        }
        float varianceNear = 0f, varianceFar = 0f, covariance = 0f;
        float minimum = float.MaxValue, maximum = float.MinValue;
        for (int i = 0; i < near.Length; i++)
        {
            float a = near[i] - nearMean, b = far[i] - farMean;
            varianceNear += a * a; varianceFar += b * b; covariance += a * b;
            minimum = Mathf.Min(minimum, near[i]); maximum = Mathf.Max(maximum, near[i]);
        }
        float correlation = covariance / Mathf.Sqrt(varianceNear * varianceFar);
        Debug.Log($"COLLISION SPURS range={maximum - minimum:F2} correlation={correlation:F2}");
        Check(maximum - minimum > 2f && correlation > 0.2f,
            "Collision did not form irregular ridges extending into the plate");
    }

    static void FoldedBelt(bool seabed = false, bool sliding = false)
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        float baseHeight = seabed ? s.SeaLevel - 40f : 30f;
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        axes[0] = Vector3.up; axes[1] = -Vector3.up;
        if (sliding) { axes[0] = axes[1] = Vector3.forward; }
        rates[0] = rates[1] = Mathf.PI * 0.5f / s.G.N * 0.016f;
        if (sliding) rates[1] = -rates[0];
        typeof(PlanetSim).GetField("speedNorm", Private).SetValue(s, 0.5f / rates[0]);
        for (int c = 0; c < s.M; c++)
        {
            s.plate[c] = (byte)(s.G.Dir[c].z < 0f ? 1 : 0);
            s.rock[c] = baseHeight + 2f * (float)((c * 2654435761u >> 8) % 1000) / 1000f;
            s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        typeof(PlanetSim).GetMethod("ComputeActivity", Private).Invoke(s, null);
        Array.Clear(s.rift, 0, s.M);
        if (sliding)
        {
            double before = Solid(s);
            for (int i = 0; i < 1500; i++) Move(s, 0.5f);
            Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Sliding changed crust volume");
        }
        else MoveWithMantle(s, 1500, 0.5f, true);
        int row = s.G.N / 2, boundary = 0;
        if (sliding)
        {
            for (int i = 1; i < s.G.N; i++)
                if (s.plate[s.G.CellIndex(0, i, row)] != s.plate[s.G.CellIndex(0, i - 1, row)]) { boundary = i; break; }
        }
        else
            for (int i = 0; i < s.G.N; i++)
                if (s.conv[s.G.CellIndex(0, i, row)] > s.conv[s.G.CellIndex(0, boundary, row)]) boundary = i;
        int ridges = 0;
        float lowest = float.MaxValue, highest = float.MinValue;
        for (int i = Math.Max(1, boundary - 20); i < Math.Min(s.G.N - 1, boundary + 20); i++)
        {
            float g = s.Ground(s.G.CellIndex(0, i, row));
            lowest = Mathf.Min(lowest, g); highest = Mathf.Max(highest, g);
            if (g > s.Ground(s.G.CellIndex(0, i - 1, row)) + 0.3f && g > s.Ground(s.G.CellIndex(0, i + 1, row)) + 0.3f) ridges++;
        }
        Debug.Log($"FOLDED BELT seabed={seabed} sliding={sliding} boundary={boundary} ridges={ridges} range={lowest:F1}..{highest:F1}");
        Check(ridges >= (seabed || sliding ? 2 : 3), "A compressed plate did not buckle into several parallel ridges");
        if (seabed || sliding) Check(highest - lowest > 8f, "The folded plate stayed flat");
    }

    static PlanetSim FoldBoundaryPlanet(PlanetSim.BoundaryKind kind, bool seabed, bool flat = false, int resolution = 64, int seed = 123)
    {
        var s = new PlanetSim(new PlanetGrid(resolution, 600f));
        s.ApplyAge(4.5f);
        s.Generate(seed);
        s.plateSpeed = 0.016f;
        var axes = (Vector3[])typeof(PlanetSim).GetField("axis", Private).GetValue(s);
        var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s);
        axes[0] = kind == PlanetSim.BoundaryKind.Transform ? Vector3.forward : Vector3.up;
        axes[1] = -axes[0];
        if (kind == PlanetSim.BoundaryKind.Divergence) { axes[0] = -axes[0]; axes[1] = -axes[1]; }
        rates[0] = rates[1] = Mathf.PI * 0.5f / s.G.N * s.plateSpeed;
        typeof(PlanetSim).GetField("speedNorm", Private).SetValue(s, 0.5f / rates[0]);
        for (int c = 0; c < s.M; c++)
        {
            s.plate[c] = (byte)(s.G.Dir[c].z < 0f ? 1 : 0);
            s.rock[c] = s.SeaLevel + (seabed ? -40f : 30f) +
                (flat ? 0f : 2f * Mathf.Sin(s.G.Dir[c].z * 50f));
            s.sed[c] = 0f; s.magmaInflation[c] = 0f;
        }
        typeof(PlanetSim).GetMethod("ComputeActivity", Private).Invoke(s, null);
        int c1 = s.G.CellIndex(0, resolution / 2 - 1, resolution / 2);
        int c2 = s.G.CellIndex(0, resolution / 2, resolution / 2);
        float strength;
        Check(s.PlateBoundary(c1, c2, out strength) == kind, "Incorrect synthetic boundary kind: " + kind);
        typeof(PlanetSim).GetMethod("ComputeFoldBandpass", Private).Invoke(s, null);
        s.tick = 8;
        return s;
    }

    static void FoldBoundaryFlux(PlanetSim.BoundaryKind kind, bool seabed, bool flat = false)
    {
        var folded = FoldBoundaryPlanet(kind, seabed, flat);
        var control = FoldBoundaryPlanet(kind, seabed, flat);
        var disabled = (float[])typeof(PlanetSim).GetField("foldBandpass", Private).GetValue(control);
        Array.Clear(disabled, 0, disabled.Length);
        double before = Solid(folded);
        for (int c = 0; c < folded.M; c++) before += folded.mantleSolid[c] * (double)folded.G.Area[c];
        Move(folded, 0.5f);
        Move(control, 0.5f);
        float effect = 0f;
        for (int j = 28; j < 36; j++)
            for (int i = 25; i < 39; i++)
            {
                int c = folded.G.CellIndex(0, i, j);
                effect += Mathf.Abs(folded.Ground(c) - control.Ground(c));
            }
        Debug.Log($"FOLD FLUX kind={kind} seabed={seabed} flat={flat} effect={effect:F5}");
        if (kind == PlanetSim.BoundaryKind.Divergence)
            Check(effect < 0.0001f, "Folding was activated at a divergent boundary");
        else
            Check(effect > 0.01f, "Folding was suppressed at " + kind + (seabed ? " underwater" : " on land"));
        double after = Solid(folded);
        for (int c = 0; c < folded.M; c++) after += folded.mantleSolid[c] * (double)folded.G.Area[c];
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002,
            $"Fold flux changed crust volume: {before} -> {after}");
    }

    public static void RunFoldRegressions()
    {
        FoldBoundaryFlux(PlanetSim.BoundaryKind.Collision, false);
        FoldBoundaryFlux(PlanetSim.BoundaryKind.Collision, false, true);
        FoldBoundaryFlux(PlanetSim.BoundaryKind.Subduction, true);
        FoldBoundaryFlux(PlanetSim.BoundaryKind.Transform, false);
        FoldBoundaryFlux(PlanetSim.BoundaryKind.Divergence, false);
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Divergence, false);
        var seed = (float[])typeof(PlanetSim).GetField("foldSeed", Private).GetValue(s);
        Array.Clear(seed, 0, seed.Length);
        int source = s.G.CellIndex(0, 31, 32), opposite = s.G.CellIndex(0, 32, 32);
        seed[source] = 1f;
        typeof(PlanetSim).GetMethod("ComputeFoldZone", Private).Invoke(s, null);
        var zone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(s);
        Check(zone[source] > 0.9f && zone[opposite] == 0f, "Fold zone leaked across a plate boundary");
        Debug.Log("FOLD REGRESSIONS PASSED");
    }

    static void MountainCrestProfile(int resolution = 64, int seed = 123)
    {
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, false, resolution, seed);
        int scale = resolution / 64;
        for (int j = 0; j < s.G.N; j++)
            for (int i = 0; i < s.G.N; i++)
            {
                int c = s.G.CellIndex(0, i, j);
                float x = (i + 0.5f - resolution / 2f) / scale;
                s.rock[c] = 30f + 100f * Mathf.Exp(-0.15f * x * x);
            }
        double before = Solid(s);
        for (int c = 0; c < s.M; c++) before += s.mantleSolid[c] * (double)s.G.Area[c];
        int steps = resolution == 64 ? 1200 : 400;
        float dt = resolution == 64 ? 0.1f : 0.3f;
        for (int t = 0; t < steps; t++) { Move(s, dt); s.tick += 8; }
        float min = float.MaxValue, max = float.MinValue;
        var profile = new float[48 * scale];
        for (int j = 8 * scale; j < 56 * scale; j++)
        {
            float peak = float.MinValue;
            for (int i = 26 * scale; i < 38 * scale; i++) peak = Mathf.Max(peak, s.Ground(s.G.CellIndex(0, i, j)));
            profile[j - 8 * scale] = peak;
            min = Mathf.Min(min, peak); max = Mathf.Max(max, peak);
        }
        float deepestCol = 0f;
        for (int j = 4 * scale; j < profile.Length - 4 * scale; j++)
        {
            float left = profile[j - 4 * scale], right = profile[j + 4 * scale];
            for (int d = 4 * scale + 1; d <= 20 * scale; d++)
            {
                if (j - d >= 0) left = Mathf.Max(left, profile[j - d]);
                if (j + d < profile.Length) right = Mathf.Max(right, profile[j + d]);
            }
            deepestCol = Mathf.Max(deepestCol, Mathf.Min(left, right) - profile[j]);
        }
        Debug.Log($"CREST PROFILE resolution={resolution} seed={seed} range={max-min:F2} passDepth={deepestCol:F2}");
        Check(max - min > 15f && deepestCol > 10f, "Collision ridge did not form distinct peaks and a pass");
        double after = Solid(s);
        for (int c = 0; c < s.M; c++) after += s.mantleSolid[c] * (double)s.G.Area[c];
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Crest shaping changed crust volume");
    }

    static void FoldMountainReach()
    {
        var low = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var high = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        for (int j = 0; j < high.G.N; j++)
            for (int i = 28; i <= 35; i++)
                high.rock[high.G.CellIndex(0, i, j)] = high.SeaLevel + 150f;
        typeof(PlanetSim).GetMethod("ComputeFoldZone", Private).Invoke(low, null);
        typeof(PlanetSim).GetMethod("ComputeFoldZone", Private).Invoke(high, null);
        var lowZone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(low);
        var highZone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(high);
        int c1 = low.G.CellIndex(0, 20, 32);
        Debug.Log($"FOLD REACH low={lowZone[c1]:F4} high={highZone[c1]:F4}");
        Check(lowZone[c1] < 0.04f && highZone[c1] > 0.1f, "Mountain height did not extend the folding zone");

        var control = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        for (int j = 0; j < control.G.N; j++)
            for (int i = 28; i <= 35; i++)
                control.rock[control.G.CellIndex(0, i, j)] = control.SeaLevel + 150f;
        typeof(PlanetSim).GetMethod("ComputeFoldBandpass", Private).Invoke(high, null);
        typeof(PlanetSim).GetMethod("ComputeFoldBandpass", Private).Invoke(control, null);
        var disabled = (float[])typeof(PlanetSim).GetField("foldBandpass", Private).GetValue(control);
        Array.Clear(disabled, 0, disabled.Length);
        Move(high, 0.5f);
        Move(control, 0.5f);
        float effect = 0f;
        for (int j = 28; j < 36; j++)
        {
            int c = high.G.CellIndex(0, 20, j);
            effect += Mathf.Abs(high.Ground(c) - control.Ground(c));
        }
        Debug.Log($"DISTANT FOLD FLUX effect={effect:F5}");
        Check(effect > 0.001f, "Extended zone did not produce folding");
    }

    static void LocalFoldReference()
    {
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var seed = (float[])typeof(PlanetSim).GetField("foldSeed", Private).GetValue(s);
        Array.Clear(seed, 0, seed.Length);
        int high = s.G.CellIndex(0, 31, 24), low = s.G.CellIndex(0, 31, 40);
        int sample = s.G.CellIndex(0, 28, 40);
        seed[high] = seed[low] = 1f;
        s.rock[high] = 150f; s.rock[low] = 80f;
        typeof(PlanetSim).GetMethod("ComputeFoldZone", Private).Invoke(s, null);
        var peak = (float[])typeof(PlanetSim).GetField("foldPeak", Private).GetValue(s);
        Check(Mathf.Abs(peak[sample] - 80f) < 0.01f, "Fold used a distant summit instead of its closest boundary relief");
    }

    static void FoldOrigins()
    {
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var seed = (float[])typeof(PlanetSim).GetField("foldSeed", Private).GetValue(s);
        Array.Clear(seed, 0, seed.Length);
        for (int j = 8; j < 56; j++)
        {
            int c = s.G.CellIndex(0, 31, j);
            seed[c] = 1f;
            s.rock[c] = 80f + 30f * Mathf.Cos(j * Mathf.PI * 0.5f);
        }
        typeof(PlanetSim).GetMethod("ComputeFoldZone", Private).Invoke(s, null);
        var origins = (float[])typeof(PlanetSim).GetField("foldOrigins", Private).GetValue(s);
        var spur = (float[])typeof(PlanetSim).GetField("foldSpur", Private).GetValue(s);
        int peaks = 0, passes = 0, skipped = 0, extended = 0;
        for (int j = 10; j < 54; j += 2)
        {
            int c = s.G.CellIndex(0, 31, j);
            if (origins[c] == 0f) { skipped++; continue; }
            if (j % 4 == 0) peaks++; else passes++;
            if (spur[s.G.CellIndex(0, 28, j)] > 0f) extended++;
        }
        Check(peaks > 0 && passes > 0 && skipped > 0 && extended > 0,
            "Fold spurs did not select and extend from some peaks and passes");
        var ceiling = typeof(PlanetSim).GetMethod("FoldCeiling", BindingFlags.Static | BindingFlags.NonPublic);
        float near = (float)ceiling.Invoke(null, new object[] { 10f, 100f, 1f, 130f });
        float far = (float)ceiling.Invoke(null, new object[] { 10f, 100f, 0.4f, 30f });
        Check(Mathf.Abs(near - 112f) < 0.001f && far < near,
            "Mountain fold ceiling was not 102% of its local relief or did not decrease away from it");
    }

    static void FoldSpurGrows()
    {
        var shaped = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var control = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        int origin = shaped.G.CellIndex(0, 31, 32), target = shaped.G.CellIndex(0, 28, 32);
        foreach (var s in new[] { shaped, control })
        {
            var zone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(s);
            var peak = (float[])typeof(PlanetSim).GetField("foldPeak", Private).GetValue(s);
            var anchors = (int[])typeof(PlanetSim).GetField("foldAnchor", Private).GetValue(s);
            var band = (float[])typeof(PlanetSim).GetField("foldBandpass", Private).GetValue(s);
            var spur = (float[])typeof(PlanetSim).GetField("foldSpur", Private).GetValue(s);
            Array.Clear(band, 0, band.Length); Array.Clear(spur, 0, spur.Length);
            for (int c = 0; c < s.M; c++) { zone[c] = 1f; peak[c] = 150f; anchors[c] = origin; }
            s.rock[origin] = 150f;
        }
        var selected = (float[])typeof(PlanetSim).GetField("foldSpur", Private).GetValue(shaped);
        for (int i = 23; i <= 30; i++) selected[shaped.G.CellIndex(0, i, 32)] = 1f;
        double before = Solid(shaped);
        for (int i = 0; i < 30; i++) { Move(shaped, 0.2f); Move(control, 0.2f); }
        Check(shaped.Ground(target) > control.Ground(target) + 0.1f, "Selected fold spur did not grow from its boundary");
        Check(Math.Abs(Solid(shaped) - before) < Math.Abs(before) * 0.00002, "Fold spur changed crust volume");
    }

    static void FoldValleyProximity()
    {
        var near = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var far = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        int crest = near.G.CellIndex(0, 24, 32);
        int valley = near.G.CellIndex(0, 25, 32);
        int distant = near.G.CellIndex(0, 42, 32);
        foreach (var s in new[] { near, far })
        {
            var zone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(s);
            var band = (float[])typeof(PlanetSim).GetField("foldBandpass", Private).GetValue(s);
            var anchor = (int[])typeof(PlanetSim).GetField("foldAnchor", Private).GetValue(s);
            for (int c = 0; c < s.M; c++)
            {
                s.plate[c] = 0; s.rock[c] = 100f; s.sed[c] = 0f; s.magmaInflation[c] = 0f;
                s.conv[c] = s.rift[c] = 0f; zone[c] = 1f; band[c] = 0f;
                anchor[c] = s == near ? c : distant;
            }
            s.rock[crest] = 100f; s.rock[valley] = 20f;
            band[crest] = 10f; band[valley] = -10f;
        }
        double beforeNear = Solid(near), beforeFar = Solid(far);
        for (int i = 0; i < 5; i++) { Move(near, 0.2f); Move(far, 0.2f); }
        float nearHeight = near.Ground(valley), farHeight = far.Ground(valley);
        Debug.Log($"FOLD VALLEYS near={nearHeight:F2} far={farHeight:F2}");
        Check(nearHeight > farHeight + 0.1f, "Valley floors did not rise according to distance from the chain");
        Check(Math.Abs(Solid(near) - beforeNear) < Math.Abs(beforeNear) * 0.00002 &&
            Math.Abs(Solid(far) - beforeFar) < Math.Abs(beforeFar) * 0.00002, "Valley uplift changed crust volume");
    }

    static void SubmergedFoldValleys()
    {
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        var far = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false, true);
        int crest = s.G.CellIndex(0, 22, 32);
        int valley = s.G.CellIndex(0, 27, 32);
        int distant = s.G.CellIndex(0, 60, 32);
        foreach (var planet in new[] { s, far })
        {
            var zone = (float[])typeof(PlanetSim).GetField("foldZone", Private).GetValue(planet);
            var band = (float[])typeof(PlanetSim).GetField("foldBandpass", Private).GetValue(planet);
            var anchor = (int[])typeof(PlanetSim).GetField("foldAnchor", Private).GetValue(planet);
            var peak = (float[])typeof(PlanetSim).GetField("foldPeak", Private).GetValue(planet);
            // Les repères du profil sont fixes. Éviter qu'une rotation transporte la crête
            // hors de la cellule de référence pendant la mesure.
            var rates = (float[])typeof(PlanetSim).GetField("rate", Private).GetValue(planet);
            rates[0] = 0f;
            for (int c = 0; c < planet.M; c++)
            {
                planet.plate[c] = 0; planet.rock[c] = 100f; planet.sed[c] = 0f; planet.magmaInflation[c] = 0f;
                planet.conv[c] = planet.rift[c] = 0f; zone[c] = 1f; band[c] = 0f;
                anchor[c] = planet == s ? c : distant;
                // Le relief synthétique remplace la chaîne de 30 unités de FoldBoundaryPlanet.
                // Le plafond de soulèvement doit aussi se référer à cette nouvelle chaîne.
                peak[c] = planet.Ground(c);
            }
            for (int j = 28; j <= 36; j++)
                for (int i = 23; i <= 31; i++)
                {
                    int c = planet.G.CellIndex(0, i, j);
                    planet.rock[c] = -40f; planet.water[c] = 40f; band[c] = -10f;
                }
            band[crest] = 10f;
        }
        // Une vallée qui part de −40 peut épuiser sa colonne de manteau avant de
        // rejoindre sa crête. Reproduire le cycle de roche de StepTectonics.
        var balance = typeof(PlanetSim).GetMethod("BalanceMantle", Private);
        var circulate = typeof(PlanetSim).GetMethod("CirculateMantle", Private);
        object[] step = { 0.2f };
        void Advance(PlanetSim planet)
        {
            Move(planet, 0.2f);
            balance.Invoke(planet, step);
            circulate.Invoke(planet, step);
        }
        double before = SolidWithMantle(s), farBefore = SolidWithMantle(far);
        for (int i = 0; i < 80; i++) { Advance(s); Advance(far); }
        float ridge = s.Ground(crest) - s.SeaLevel;
        float floor = s.Ground(valley) - s.SeaLevel;
        Debug.Log($"SUBMERGED FOLD ridge={ridge:F2} valley={floor:F2} ratio={floor / ridge:F3}");
        Check(ridge > 0f && floor > -30f, "Submerged fold valley did not rise significantly: " + floor);
        for (int i = 0; i < 80; i++) { Advance(s); Advance(far); }
        ridge = s.Ground(crest) - s.SeaLevel;
        floor = s.Ground(valley) - s.SeaLevel;
        Debug.Log($"SUBMERGED FOLD LATER ridge={ridge:F2} valley={floor:F2} ratio={floor / ridge:F3}");
        for (int i = 0; i < 80; i++) { Advance(s); Advance(far); }
        ridge = s.Ground(crest) - s.SeaLevel;
        floor = s.Ground(valley) - s.SeaLevel;
        Debug.Log($"SUBMERGED FOLD FINAL ratio={floor / ridge:F3}");
        Check(Math.Abs(SolidWithMantle(s) - before) < Math.Abs(before) * 0.00002 &&
            Math.Abs(SolidWithMantle(far) - farBefore) < Math.Abs(farBefore) * 0.00002,
            "Submerged valley uplift changed crust volume");
        Check(ridge > 0f && floor / ridge >= 0.45f && floor / ridge <= 0.75f,
            "Submerged valley did not continue rising toward its nearby ridge: " + floor / ridge);
        for (int i = 0; i < 160; i++) { Advance(s); Advance(far); }
        ridge = s.Ground(crest) - s.SeaLevel;
        floor = s.Ground(valley) - s.SeaLevel;
        float farRatio = (far.Ground(valley) - far.SeaLevel) / (far.Ground(crest) - far.SeaLevel);
        Debug.Log($"SUBMERGED FOLD NEAR/FAR ratios={floor / ridge:R}/{farRatio:R}");
        // Loin de la chaîne, 45 % est la cible asymptotique. Vérifier la convergence
        // à la précision des float, même si le dernier arrondi se fait par défaut.
        Check(ridge > 0f && floor / ridge >= 0.60f && floor / ridge <= 0.75f &&
            Mathf.Approximately(farRatio, 0.45f) && farRatio < floor / ridge - 0.05f,
            "Submerged valleys did not reach their respective targets: " + floor / ridge + "/" + farRatio);
        Check(Math.Abs(SolidWithMantle(s) - before) < Math.Abs(before) * 0.00002 &&
            Math.Abs(SolidWithMantle(far) - farBefore) < Math.Abs(farBefore) * 0.00002,
            "Submerged valley uplift changed rock volume after settling");
    }

    public static void RunSubmergedFoldValleys()
    {
        SubmergedFoldValleys();
    }

    static void CollisionCliffTransition()
    {
        var collision = MakePlanet();
        var control = MakePlanet();
        int peak = collision.G.CellIndex(0, 8, 8), neighbor = collision.G.Nbr[peak * 4 + 1];
        foreach (var s in new[] { collision, control })
        {
            Array.Clear((float[])typeof(PlanetSim).GetField("rate", Private).GetValue(s), 0, PlanetSim.PlateCount);
            s.plateSpeed = 0f;
            for (int c = 0; c < s.M; c++) { s.rock[c] = 20f; s.sed[c] = 0f; s.magmaInflation[c] = 0f; }
            s.rock[peak] = 120f; s.plate[neighbor] = 1;
        }
        collision.conv[peak] = collision.conv[neighbor] = 1f;
        double before = Solid(collision);
        Move(collision, 0.05f); Move(control, 0.05f);
        float collisionDrop = collision.Ground(peak) - collision.Ground(neighbor);
        float controlDrop = control.Ground(peak) - control.Ground(neighbor);
        Check(collisionDrop < controlDrop, "Collision boundary did not soften the cliff");
        Check(Math.Abs(Solid(collision) - before) < Math.Abs(before) * 0.000002, "Collision smoothing changed crust volume");
    }

    public static void RunMountainRegressions()
    {
        LocalFoldReference();
        FoldOrigins();
        FoldSpurGrows();
        FoldValleyProximity();
        CollisionCliffTransition();
        FoldMountainReach();
        MountainCrestProfile();
        MountainCrestProfile(128);
        MountainCrestProfile(64, 456);
        Debug.Log("MOUNTAIN REGRESSIONS PASSED");
    }

    static int RiftWidth(PlanetSim s)
    {
        int left = 32, right = 32;
        if (s.Ground(s.G.CellIndex(0, 32, 32)) >= s.SeaLevel) return 0;
        while (left > 0 && s.Ground(s.G.CellIndex(0, left - 1, 32)) < s.SeaLevel) left--;
        while (right < 63 && s.Ground(s.G.CellIndex(0, right + 1, 32)) < s.SeaLevel) right++;
        return right - left + 1;
    }

    static void GrowingRiftOcean()
    {
        var rift = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Divergence, false, true);
        var balance = typeof(PlanetSim).GetMethod("BalanceMantle", Private);
        var circulate = typeof(PlanetSim).GetMethod("CirculateMantle", Private);
        int earlyWidth = 0;
        for (int i = 0; i < 1200; i++)
        {
            Move(rift, 0.5f);
            balance.Invoke(rift, new object[] { 0.5f });
            circulate.Invoke(rift, new object[] { 0.5f });
            rift.tick += 75;
            if (i == 199) earlyWidth = RiftWidth(rift);
        }
        int laterWidth = RiftWidth(rift);
        Debug.Log($"RIFT OCEAN width100={earlyWidth} width600={laterWidth}");
        Check(earlyWidth > 0 && laterWidth >= earlyWidth + 6, "Ocean did not widen with plate divergence");
    }

    static void CoastalMountainFolds()
    {
        var mountain = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Subduction, true, true);
        for (int j = 0; j < mountain.G.N; j++)
            for (int i = 0; i < mountain.G.N; i++)
            {
                int c = mountain.G.CellIndex(0, i, j);
                mountain.rock[c] = mountain.SeaLevel - 40f + 190f * Mathf.Exp(-0.4f * (i - 31.5f) * (i - 31.5f));
            }
        double before = Solid(mountain);
        for (int c = 0; c < mountain.M; c++) before += mountain.mantleSolid[c] * (double)mountain.G.Area[c];
        for (int i = 0; i < 2500; i++)
        {
            Move(mountain, 0.2f);
            mountain.tick += 30;
        }
        int peak = 28;
        for (int x = 29; x <= 35; x++)
            if (mountain.Ground(mountain.G.CellIndex(0, x, 32)) > mountain.Ground(mountain.G.CellIndex(0, peak, 32))) peak = x;
        float summit = mountain.Ground(mountain.G.CellIndex(0, peak, 32));
        float valley = summit, closest = float.NaN;
        for (int x = peak + 1; x < 50; x++)
        {
            int cell = mountain.G.CellIndex(0, x, 32);
            float g = mountain.Ground(cell);
            valley = Mathf.Min(valley, g);
            if (g > valley + 8f && g >= mountain.Ground(mountain.G.CellIndex(0, x - 1, 32)) &&
                g > mountain.Ground(mountain.G.CellIndex(0, x + 1, 32)))
            {
                closest = g;
                break;
            }
        }
        float ratio = (closest - mountain.SeaLevel) / (summit - mountain.SeaLevel);
        Debug.Log($"COASTAL FOLD summit={summit:F2} fold={closest:F2} valley={valley:F2} ratio={ratio:F3} valleyRatio={(valley - mountain.SeaLevel) / (closest - mountain.SeaLevel):F3}");
        Check(!float.IsNaN(closest) && closest > mountain.SeaLevel && ratio >= 0.95f && ratio <= 1.02f,
            "The nearest coastal fold did not reach 95–102% of its mountain: " + ratio);
        float valleyRatio = (valley - mountain.SeaLevel) / (closest - mountain.SeaLevel);
        Check(valleyRatio >= 0.45f && valleyRatio <= 0.75f, "Coastal fold valley is outside 45–75% of its ridge: " + valleyRatio);
        double after = Solid(mountain);
        for (int c = 0; c < mountain.M; c++) after += mountain.mantleSolid[c] * (double)mountain.G.Area[c];
        Check(Math.Abs(after - before) < Math.Abs(before) * 0.00002, "Coastal folding changed solid volume");
    }

    static void EvolvingCrests()
    {
        var s = FoldBoundaryPlanet(PlanetSim.BoundaryKind.Collision, false);
        var compute = typeof(PlanetSim).GetMethod("ComputeFoldBandpass", Private);
        var field = typeof(PlanetSim).GetField("crestShape", Private);
        s.tick = 0;
        compute.Invoke(s, null);
        var start = (float[])((float[])field.GetValue(s)).Clone();
        s.tick = 1;
        compute.Invoke(s, null);
        var next = (float[])field.GetValue(s);
        float maxJump = 0f;
        for (int c = 0; c < s.M; c++) maxJump = Mathf.Max(maxJump, Mathf.Abs(next[c] - start[c]));
        s.tick = 120 * PlanetSim.TicksPerYear;
        compute.Invoke(s, null);
        var later = (float[])field.GetValue(s);
        double meanChange = 0;
        for (int c = 0; c < s.M; c++) meanChange += Math.Abs(later[c] - start[c]);
        meanChange /= s.M;
        Debug.Log($"CREST EVOLUTION meanChange={meanChange:F3} maxTickJump={maxJump:F5}");
        Check(meanChange > 0.05 && maxJump < 0.001f, "Crest pattern did not evolve smoothly over time");
    }

    public static void RunEvolutionRegressions()
    {
        EvolvingCrests();
        GrowingRiftOcean();
        CoastalMountainFolds();
        Debug.Log("EVOLUTION REGRESSIONS PASSED");
    }

    public static void RunCoastalMountainFolds()
    {
        CoastalMountainFolds();
    }

    static void SectorCollapse()
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        for (int c = 0; c < s.M; c++) { s.rock[c] = 20f; s.sed[c] = 0f; }
        int peak = s.G.CellIndex(0, 32, 32);
        s.rock[peak] = 90f;
        for (int k = 0; k < 4; k++) { int n = s.G.Nbr[peak * 4 + k]; if (n >= 0) s.rock[n] = 70f; }
        double before = Solid(s);
        bool ok = s.SectorCollapse(peak, new System.Random(5));
        Debug.Log($"SECTOR COLLAPSE ok={ok} peak={s.Ground(peak):F1}");
        Check(ok && s.Ground(peak) < 80f, "Sector collapse did not lower the summit");
        Check(Math.Abs(Solid(s) - before) < Math.Abs(before) * 0.00002, "Sector collapse changed crust volume");
    }

    public static void RunCrustRegressions()
    {
        FlatRotation();
        MaterialTransport();
        OceanFloorTransport();
        TrenchTransport();
        FaceAndPlateBoundary();
        RiftSupply();
        ComputedCollisionForeland();
        Debug.Log("CRUST REGRESSIONS PASSED");
    }

    public static void Run()
    {
        RunCrustRegressions();
        OldMountainRelaxation();
        ExtremeCliffRelaxation();
        MountainDrift();
        PlateLifecycle();
        PlateSaveCompatibility();
        MantleTransport();
        CompressionRelief();
        PlateShortening();
        MountainForelandCompression();
        VolcanoDome();
        VolcanicFootprint();
        VolcanicFaceBoundary();
        VolcanicFlanks();
        HotspotAndPlateDrift();
        MagmaWithoutPlates();
        DistributedEarthquakes();
        EarthquakeRelief();
        CollisionRelief();
        ValleyBetweenCollisions();
        SubductionRelief(true);
        SubductionRelief(false);
        PlateDrift();
        VisibleDriftOver170Years();
        CollisionSpurs();
        FoldedBelt();
        FoldedBelt(true);
        FoldedBelt(true, true);
        RunFoldRegressions();
        RunMountainRegressions();
        RunEvolutionRegressions();
        SectorCollapse();
        LongTermSeaLevel();
        Debug.Log("TECTONIC VALIDATION PASSED");
    }
}
