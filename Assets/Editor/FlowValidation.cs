using System;
using System.IO;
using System.Reflection;
using LivingPlanet;
using UnityEngine;

// Exécutable en batch Unity avec -executeMethod FlowValidation.Run.
public static class FlowValidation
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    sealed class CalvingRandom : System.Random
    {
        readonly int cell;
        public CalvingRandom(int cell) { this.cell = cell; }
        public override int Next(int maxValue) { return cell; }
        public override double NextDouble() { return 0d; }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static double Solid(PlanetSim s)
    {
        double geology, water, salt, weighted;
        s.MaterialIndices(out geology, out water, out salt, out weighted);
        return weighted;
    }

    static double Weighted(PlanetSim s, params float[][] fields)
    {
        double total = 0;
        for (int c = 0; c < s.M; c++)
            for (int i = 0; i < fields.Length; i++)
                total += fields[i][c] * (double)s.G.Area[c];
        return total;
    }

    static void Near(double before, double after, string message)
    {
        Check(Math.Abs(before - after) <= Math.Max(0.00001, Math.Abs(before) * 0.00001), message + ": " + before + " -> " + after);
    }

    static void AreaWeightedTransfers()
    {
        var g = new PlanetGrid(12, 56.25f);
        int source = g.CellIndex(0, 0, 2);

        var hydro = new PlanetSim(g);
        for (int c = 0; c < hydro.M; c++) hydro.rock[c] = 1f;
        hydro.rock[source] = 10f;
        hydro.water[source] = 4f;
        hydro.susp[source] = 2f;
        hydro.waterState.salt[source] = 0.1f;
        double water = Weighted(hydro, hydro.water, hydro.snow);
        double sediment = Weighted(hydro, hydro.sed, hydro.susp, hydro.rock);
        double salt = Weighted(hydro, hydro.waterState.salt, hydro.waterState.deposit);
        hydro.StepHydro();
        Near(water, Weighted(hydro, hydro.water, hydro.snow, hydro.evap), "Area-weighted surface water");
        Near(sediment, Weighted(hydro, hydro.sed, hydro.susp, hydro.rock), "Area-weighted hydro sediment");
        Near(salt, Weighted(hydro, hydro.waterState.salt, hydro.waterState.deposit), "Area-weighted salt");

        var groundwater = new PlanetSim(g);
        for (int c = 0; c < groundwater.M; c++) groundwater.rock[c] = 1f;
        groundwater.rock[source] = 10f;
        groundwater.gw[source] = 2f;
        water = Weighted(groundwater, groundwater.water, groundwater.gw);
        groundwater.StepGroundwater();
        Near(water, Weighted(groundwater, groundwater.water, groundwater.gw), "Area-weighted groundwater");

        var geology = new PlanetSim(g);
        geology.tectonics = false;
        geology.uplift = 0f;
        geology.weathering = 0f;
        for (int c = 0; c < geology.M; c++) geology.rock[c] = 1f;
        geology.rock[source] = 100f;
        geology.sed[source] = 1f;
        // Un relief aussi haut s'affaisse aussi dans le manteau (isostasie) : c'est la somme qui se conserve.
        sediment = Weighted(geology, geology.rock, geology.sed, geology.mantleSolid, geology.mantleResidual);
        geology.StepGeology();
        Near(sediment, Weighted(geology, geology.rock, geology.sed, geology.mantleSolid, geology.mantleResidual),
            "Area-weighted slope transport");

        var wind = new PlanetSim(g);
        for (int c = 0; c < wind.M; c++) wind.rock[c] = 1f;
        wind.sed[source] = 2f;
        wind.mix[source * 4 + PlanetSim.Sand] = 1f;
        wind.wind[source] = g.Tan[source * 4 + 1];
        sediment = Weighted(wind, wind.sed);
        typeof(PlanetSim).GetMethod("StepWindErosion", Private).Invoke(wind, null);
        Check(wind.sed[source] < 2f, "Wind did not erode source");
        Near(sediment, Weighted(wind, wind.sed), "Area-weighted wind sediment");

        var slide = new PlanetSim(g);
        for (int c = 0; c < slide.M; c++) slide.rock[c] = 1f;
        slide.rock[source] = 100f;
        slide.sed[source] = 2f;
        sediment = Weighted(slide, slide.rock, slide.sed);
        slide.Landslide(source, 2f);
        Near(sediment, Weighted(slide, slide.rock, slide.sed), "Area-weighted landslide");

        var retreat = new PlanetSim(g);
        int sea = g.Nbr[source * 4 + 1];
        for (int c = 0; c < retreat.M; c++) retreat.rock[c] = 10f;
        retreat.rock[source] = 1f; retreat.water[source] = 3f; retreat.susp[source] = 1f;
        retreat.rock[sea] = -1f; retreat.water[sea] = 1f;
        sediment = Weighted(retreat, retreat.rock, retreat.sed, retreat.susp);
        retreat.StepHydro();
        Check(retreat.water[sea] > 1f && retreat.susp[sea] > 0f, "Retreating water did not carry sediment into the sea");
        Near(sediment, Weighted(retreat, retreat.rock, retreat.sed, retreat.susp), "Area-weighted retreat sediment");

        var volcano = new PlanetSim(g);
        volcano.tectonics = false;
        volcano.uplift = 0f;
        volcano.weathering = 0f;
        volcano.kThermal = 0f;
        for (int c = 0; c < volcano.M; c++) volcano.rock[c] = 20f;
        volcano.rock[source] = 30f;
        volcano.magma[source] = 1f;
        double beforeVolcano = Solid(volcano);
        volcano.StartVolcano(source, 1f);
        var skipSwell = typeof(PlanetSim).GetMethod("StepVolcanoes", Private);
        for (int i = 0; i < 30000 && volcano.volcanoes.Count > 0 && volcano.volcanoes[0].age < 0; i++) skipSwell.Invoke(volcano, null);
        for (int i = 0; i < 60; i++) volcano.StepGeology();
        Near(beforeVolcano, Solid(volcano), "Area-weighted volcanic deposits and lava");

        var impact = new PlanetSim(g);
        for (int c = 0; c < impact.M; c++) impact.rock[c] = 20f;
        sediment = Weighted(impact, impact.rock, impact.sed);
        var asteroid = new Asteroid { size = 1f };
        typeof(PlanetSim).GetMethod("Impact", Private).Invoke(impact, new object[] { source, asteroid, new System.Random(123) });
        Near(sediment + 0.1 * g.Area[source], Weighted(impact, impact.rock, impact.sed), "Area-weighted impact excavation");

        var air = new PlanetSim(g);
        air.tick = 1;
        for (int c = 0; c < air.M; c++)
        {
            air.rock[c] = 1f;
            air.temp[c] = 10f;
            air.hum[c] = 0.1f + 0.001f * (c % 11);
            air.wind[c] = g.Tan[c * 4 + 1] * 0.8f;
        }

        water = Weighted(air, air.hum) * air.rainK;
        air.StepClimate();
        Near(water, Weighted(air, air.hum, air.rainNow) * air.rainK, "Area-weighted atmospheric water");
    }

    static void DiagonalDrainage()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        for (int c = 0; c < s.M; c++) s.rock[c] = 9f;
        int source = s.G.CellIndex(0, 5, 5), edge = source * 4 + 3;
        int diagonal = s.G.DiagNbr[edge];
        Check(diagonal == s.G.CellIndex(0, 6, 6) &&
            s.G.DiagNbr[diagonal * 4 + s.G.DiagBack[edge]] == source, "Diagonal edge is not reciprocal");
        int crossFace = 0;
        for (int c = 0; c < s.M; c++)
            for (int k = 0; k < 4; k++)
            {
                int e = c * 4 + k, n = s.G.DiagNbr[e];
                if (n < 0) continue;
                Check(s.G.DiagBack[e] >= 0 && s.G.DiagNbr[n * 4 + s.G.DiagBack[e]] == c,
                    "Diagonal edge is not reciprocal at cell " + c);
                if (c / (s.G.N * s.G.N) != n / (s.G.N * s.G.N)) crossFace++;
            }
        Check(crossFace > 0, "Diagonal drainage did not cross cube faces");
        s.rock[source] = 10f; s.rock[diagonal] = 1f;
        s.water[source] = 2f; s.susp[source] = 0.2f; s.waterState.salt[source] = 0.01f;
        double water = Weighted(s, s.water, s.snow);
        double salt = Weighted(s, s.waterState.salt, s.waterState.deposit);
        double sediment = Weighted(s, s.rock, s.sed, s.susp);
        s.StepHydro();
        Check(s.outD[edge] > 0f && s.water[diagonal] > 0f, "Water did not flow diagonally");
        Near(water, Weighted(s, s.water, s.snow, s.evap), "Diagonal water");
        Near(salt, Weighted(s, s.waterState.salt, s.waterState.deposit), "Diagonal salt");
        Near(sediment, Weighted(s, s.rock, s.sed, s.susp), "Diagonal sediment");

        var blocked = new PlanetSim(s.G);
        for (int c = 0; c < blocked.M; c++) blocked.rock[c] = 20f;
        blocked.rock[source] = 10f; blocked.rock[diagonal] = 1f; blocked.water[source] = 2f;
        blocked.StepHydro();
        Check(blocked.outD[edge] == 0f && blocked.water[diagonal] == 0f, "Diagonal flow crossed a ridge");

        var joining = new PlanetSim(s.G);
        for (int c = 0; c < joining.M; c++) joining.rock[c] = 20f;
        joining.rock[source] = 10f; joining.water[source] = 0.5f;
        int first = s.G.Nbr[source * 4], second = s.G.Nbr[source * 4 + 1];
        joining.rock[first] = joining.rock[second] = 10.4f;
        joining.flux[first] = 1f;
        joining.StepHydro();
        Check(joining.outW[source * 4] > joining.outW[source * 4 + 1] * 1.5f,
            "Runoff did not favor the existing downstream channel");
    }

    static void GroundwaterHeadAndSprings()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 10f;
            s.rockT[c] = PlanetSim.Sandstone;
        }
        int source = s.G.CellIndex(0, 5, 5), uphill = s.G.Nbr[source * 4 + 1];
        s.rock[uphill] = 10.1f;
        s.gw[source] = s.GwCapacity(source) * 0.8f;
        s.gw[uphill] = 0.01f;
        double before = Weighted(s, s.water, s.gw);
        s.StepGroundwater();
        Check(s.gw[uphill] > 0.01f, "Groundwater did not follow hydraulic head toward higher terrain");
        Near(before, Weighted(s, s.water, s.gw, s.evap), "Groundwater head transfer");

        var spring = new PlanetSim(s.G);
        for (int c = 0; c < spring.M; c++) spring.rock[c] = 10f;
        spring.gw[source] = spring.GwCapacity(source) + 1f;
        before = Weighted(spring, spring.water, spring.gw);
        spring.StepGroundwater();
        Check(spring.water[source] > 0f && spring.gw[source] <= spring.GwCapacity(source),
            "An oversaturated aquifer did not form a spring");
        Near(before, Weighted(spring, spring.water, spring.gw, spring.evap), "Groundwater spring");

        var fresh = new PlanetSim(s.G);
        var salty = new PlanetSim(s.G);
        foreach (var aquifer in new[] { fresh, salty })
        {
            for (int c = 0; c < aquifer.M; c++) aquifer.rock[c] = 10f;
            aquifer.water[source] = 1f; aquifer.temp[source] = 10f;
        }
        salty.waterState.salt[source] = PlanetSim.OceanSalinity;
        fresh.StepGroundwater(); salty.StepGroundwater();
        Check(fresh.gw[source] > 0f && salty.gw[source] == 0f,
            "Fresh infiltration or saltwater exclusion failed");
        Near(Weighted(fresh, fresh.water, fresh.gw, fresh.evap), Weighted(salty, salty.water, salty.gw, salty.evap),
            "Fresh and saline groundwater budgets");
    }

    static void DebugWaterAndAsteroids()
    {
        var grid = new PlanetGrid(12, 56.25f);
        var normal = new PlanetSim(grid);
        var stopped = new PlanetSim(grid);
        int c = grid.CellIndex(0, 5, 5);
        foreach (var s in new[] { normal, stopped })
        {
            for (int i = 0; i < s.M; i++) s.rock[i] = 10f;
            s.water[c] = 1f; s.temp[c] = 10f;
        }
        stopped.debugFactors[(int)PlanetSim.DebugControl.Groundwater] = 0f;
        normal.StepGroundwater(); stopped.StepGroundwater();
        Check(normal.gw[c] > 0f && stopped.gw[c] == 0f, "Groundwater debug control did not stop infiltration");
        Near(Weighted(normal, normal.water, normal.gw, normal.evap),
            Weighted(stopped, stopped.water, stopped.gw, stopped.evap), "Debug groundwater balance");

        stopped.debugFactors[(int)PlanetSim.DebugControl.AsteroidSize] = 1.5f;
        normal.SpawnAsteroid(PlanetSim.AstImpact, c, new System.Random(5), 1f);
        stopped.SpawnAsteroid(PlanetSim.AstImpact, c, new System.Random(5), 1f);
        Check(Mathf.Abs(normal.asteroids[0].size - 1f) < 0.0001f &&
            Mathf.Abs(stopped.asteroids[0].size - 1.5f) < 0.0001f,
            "Asteroid debug control did not change impactor size");
    }

    static void DebugTsunamiSpeed()
    {
        var grid = new PlanetGrid(32, 150f);
        var normal = new PlanetSim(grid);
        var fast = new PlanetSim(grid);
        int source = grid.CellIndex(0, 16, 16);
        foreach (var s in new[] { normal, fast })
            for (int c = 0; c < s.M; c++) { s.rock[c] = -20f; s.water[c] = 20f; }
        fast.debugFactors[(int)PlanetSim.DebugControl.TsunamiSpeed] = 1.5f;
        double before = Weighted(normal, normal.water);
        Check(normal.SpawnTsunami(source, 7f) && fast.SpawnTsunami(source, 7f), "Could not start debug speed test");
        for (int i = 0; i < 10; i++) { normal.StepTsunamis(0.1f); fast.StepTsunamis(0.1f); }
        float difference = 0f;
        for (int c = 0; c < normal.M; c++) difference += Mathf.Abs(normal.water[c] - fast.water[c]);
        Check(difference > 0.1f, "Tsunami speed control did not change wave propagation");
        Near(before, Weighted(normal, normal.water), "Normal debug tsunami water");
        Near(before, Weighted(fast, fast.water), "Accelerated debug tsunami water");
    }

    static void TsunamiRunup()
    {
        var g = new PlanetGrid(32, 150f);
        var s = new PlanetSim(g);
        for (int c = 0; c < s.M; c++) s.rock[c] = 30f;
        for (int j = 0; j < g.N; j++)
            for (int i = 0; i < g.N; i++)
            {
                int c = g.CellIndex(0, i, j);
                if (i < 16)
                {
                    s.rock[c] = -10f; s.water[c] = 10f;
                    s.waterState.salt[c] = 10f * PlanetSim.OceanSalinity;
                }
                else if (i != 19)
                {
                    s.rock[c] = 0.1f; s.sed[c] = 0.2f;
                    s.mix[c * 4 + PlanetSim.Sand] = 1f;
                }
            }
        int source = g.CellIndex(0, 10, 16);
        int coast = g.CellIndex(0, 16, 16);
        int behindWall = g.CellIndex(0, 20, 16);
        int isolated = g.CellIndex(1, 16, 16);
        s.water[isolated] = 2f; s.susp[isolated] = 0.4f;
        double water = Weighted(s, s.water);
        double salt = Weighted(s, s.waterState.salt);
        double sediment = Weighted(s, s.rock, s.sed, s.susp);
        double movableSediment = Weighted(s, s.sed, s.susp);
        s.SpawnTsunami(source, 7f);
        Check(s.tsunamis.Count == 1 && s.water[source] > 10f, "Tsunami did not lift the water at its source");
        Check(s.TsunamiElevation(source) > 0f && s.TsunamiElevation(isolated) == 0f,
            "Tsunami visualization did not follow the simulated water elevation");
        Near(water, Weighted(s, s.water), "Tsunami source water");
        Near(salt, Weighted(s, s.waterState.salt), "Tsunami source salt");
        float peak = 0f, lateMinimum = float.MaxValue, minSoil = s.sed[coast], maxSuspension = 0f;
        bool sedimentRetreated = false;
        for (int i = 0; i < 500; i++)
        {
            s.StepTsunamis(0.1f);
            if (i == 20) TsunamiSaveContinuation(s);
            peak = Mathf.Max(peak, s.water[coast]);
            minSoil = Mathf.Min(minSoil, s.sed[coast]);
            maxSuspension = Mathf.Max(maxSuspension, s.susp[coast]);
            int seaEdge = coast * 4;
            if (s.water[coast] < peak * 0.9f && s.susp[coast] > 0f &&
                Vector3.Dot(s.TsunamiFlow(coast), g.Tan[seaEdge]) > 0.01f) sedimentRetreated = true;
            if (i > 300) lateMinimum = Mathf.Min(lateMinimum, s.water[coast]);
        }
        Check(peak > 1f, "Tsunami did not produce a visible coastal runup: " + peak);
        Check(lateMinimum < peak * 0.8f, "Tsunami water did not retreat: " + peak + " -> " + lateMinimum);
        Check(s.water[behindWall] < 0.001f, "Tsunami crossed an impermeable ridge");
        Check(s.water[isolated] == 2f && s.susp[isolated] == 0.4f,
            "Tsunami disturbed an isolated lake");
        Check(minSoil < 0.2f && maxSuspension > 0f,
            "Tsunami did not erode and carry coastal sediment: " + minSoil + ", " + maxSuspension);
        Check(sedimentRetreated, "Retreating tsunami did not carry sediment toward the sea");
        Near(water, Weighted(s, s.water), "Area-weighted tsunami water");
        Near(salt, Weighted(s, s.waterState.salt), "Area-weighted tsunami salt");
        double sedimentError = Math.Abs(sediment - Weighted(s, s.rock, s.sed, s.susp));
        Check(sedimentError < Math.Max(0.001, movableSediment * 0.0001),
            "Tsunami sediment balance error: " + sedimentError);
        Debug.Log("Tsunami coastal peak " + peak + ", retreat " + lateMinimum);
        var separated = new PlanetSim(g);
        for (int c = 0; c < separated.M; c++) separated.rock[c] = 30f;
        for (int j = 10; j <= 22; j++)
            for (int i = 3; i <= 10; i++)
            {
                int c = g.CellIndex(0, i, j);
                separated.rock[c] = -10f; separated.water[c] = 10f;
            }
        int isolatedSea = g.CellIndex(0, 12, 16);
        separated.rock[isolatedSea] = -10f; separated.water[isolatedSea] = 10f;
        Check(separated.SpawnTsunami(source, 7f), "Tsunami failed to start in a connected sea");
        Check(separated.water[isolatedSea] == 10f, "Tsunami source transferred water across land");
    }

    static void TsunamiOpenSea()
    {
        var g = new PlanetGrid(64, 600f);
        var s = new PlanetSim(g);
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = -41f; s.sed[c] = 1f; s.water[c] = 40f;
            s.mix[c * 4 + PlanetSim.Sand] = 1f;
            s.waterState.salt[c] = 40f * PlanetSim.OceanSalinity;
        }
        int source = g.CellIndex(0, 32, 32), far = -1;
        for (int c = 0; c < s.M && far < 0; c++)
            if (Mathf.Abs(Vector3.Angle(g.Dir[source], g.Dir[c]) * Mathf.Deg2Rad * g.Radius - 600f) < g.CellSize * 0.5f) far = c;
        double water = Weighted(s, s.water), salt = Weighted(s, s.waterState.salt);
        Check(far >= 0 && s.SpawnTsunami(source, 7f), "Could not start open-sea tsunami");
        float arrival = -1f, time = 0f;
        while (s.tsunamis.Count > 0)
        {
            Check(time < 100f, "Tsunami lasted more than 100 seconds");
            s.StepTsunamis(0.1f);
            time += 0.1f;
            if (arrival < 0f && Mathf.Abs(s.TsunamiElevation(far)) > 0.05f) arrival = time;
        }
        Debug.Log("Open-sea tsunami arrival " + arrival);
        Check(arrival > 27f && arrival < 33f,
            "Tsunami did not propagate at the former open-sea speed: " + arrival);
        float roughest = 0f;
        for (int c = 0; c < s.M; c++)
        {
            roughest = Mathf.Max(roughest, Mathf.Abs(s.Ground(c) + s.water[c]));
            Check(s.Ground(c) == -40f, "Tsunami scoured a deep sea bed at cell " + c);
        }
        Check(roughest < 0.3f, "Tsunami left the open sea rough: " + roughest);
        Near(water, Weighted(s, s.water), "Open-sea tsunami water");
        Near(salt, Weighted(s, s.waterState.salt), "Open-sea tsunami salt");
    }

    static void ObliqueImpactCrater()
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        for (int c = 0; c < s.M; c++) { s.rock[c] = 20f; s.water[c] = 0f; }
        int source = s.G.CellIndex(0, 32, 32);
        Vector3 n = s.G.Dir[source];
        Vector3 along = Vector3.ProjectOnPlane(s.G.Tan[source * 4], n).normalized;
        Vector3 across = Vector3.Cross(n, along).normalized;
        float tilt = 75f * Mathf.Deg2Rad;
        var asteroid = new Asteroid { size = 0.5f, vel = -n * Mathf.Cos(tilt) + along * Mathf.Sin(tilt) };
        typeof(PlanetSim).GetMethod("Impact", Private).Invoke(s, new object[] { source, asteroid, new System.Random(7) });
        float rw = s.G.CellSize * (2.5f + 5f * 0.5f), length = rw * 2.4f;
        float downRim = 0f, upRim = 0f, trench = 0f;
        for (int c = 0; c < s.M; c++)
        {
            Vector3 d = s.G.Dir[c] - n;
            float up = -Vector3.Dot(d, along) * s.G.Radius, lateral = Mathf.Abs(Vector3.Dot(d, across)) * s.G.Radius;
            float delta = s.rock[c] + s.sed[c] - 20f;
            if (lateral > rw * 0.3f) continue;
            if (up < -0.9f * length && up > -1.4f * length) downRim = Mathf.Max(downRim, delta);
            if (up > 0.9f * length && up < 1.4f * length) upRim = Mathf.Max(upRim, delta);
            if (up > 1.4f * length && up < 2f * length) trench = Mathf.Min(trench, delta);
        }
        Debug.Log("Oblique crater downRim=" + downRim + " upRim=" + upRim + " trench=" + trench);
        Check(downRim > 1f, "Oblique impact has no raised downrange rim: " + downRim);
        Check(upRim < downRim * 0.35f, "Oblique impact uprange rim is not open: " + upRim + " vs " + downRim);
        Check(trench < -0.5f, "Oblique impact left no trace on the arrival side: " + trench);
    }

    static void TsunamiImpactCrater()
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = -40f; s.water[c] = 40f;
            s.waterState.salt[c] = 40f * PlanetSim.OceanSalinity;
        }
        int source = s.G.CellIndex(0, 32, 32);
        double water = Weighted(s, s.water), salt = Weighted(s, s.waterState.salt);
        var asteroid = new Asteroid { size = 1.5f, vel = -s.G.Dir[source] };
        typeof(PlanetSim).GetMethod("Impact", Private).Invoke(s, new object[] { source, asteroid, new System.Random(123) });
        Check(s.tsunamis.Count == 1, "Ocean impact did not create a tsunami");
        for (int c = 0; c < s.M; c++)
            Check(s.water[c] == 40f, "Impact added a separate water impulse at cell " + c);
        float initial = -s.TsunamiElevation(source);
        Check(initial > 5f, "Impact crater depression was not included in the tsunami");
        TsunamiSaveContinuation(s);
        for (int i = 0; i < 400; i++) s.StepTsunamis(0.1f);
        float residual = Mathf.Abs(s.Ground(source) + s.water[source]);
        Debug.Log("Impact tsunami depression " + initial + " -> " + residual);
        Check(residual < initial * 0.5f, "Impact crater left a persistent water depression: " + initial + " -> " + residual);
        Near(water, Weighted(s, s.water, s.gw, s.snow), "Impact tsunami water");
        Near(salt, Weighted(s, s.waterState.salt, s.waterState.deposit), "Impact tsunami salt");
    }

    static void FastTsunamiControls()
    {
        var grid = new PlanetGrid(32, 300f);
        int source = grid.CellIndex(0, 16, 16);
        var rnd = new System.Random(42);
        foreach (bool toolbar in new[] { false, true })
        {
            var s = new PlanetSim(grid) { fastForward = true };
            for (int c = 0; c < s.M; c++) s.rock[c] = 10f;
            if (toolbar) s.Disaster(4, source, 1f, rnd);
            else s.ForceTsunami(source);
            Check(s.tsunamiCount == 0 && !s.TsunamiVisible && s.alerts.Count == 1 &&
                s.alerts[0].text.Contains("aucune mer"), "Fast tsunami reported success on dry land");

            for (int c = 0; c < s.M; c++)
            {
                s.rock[c] = -40f; s.water[c] = 40f;
                s.waterState.salt[c] = 40f * PlanetSim.OceanSalinity;
            }
            double water = Weighted(s, s.water), salt = Weighted(s, s.waterState.salt, s.waterState.deposit);
            if (toolbar) s.Disaster(4, source, 1f, rnd);
            else s.ForceTsunami(source);
            Check(s.tsunamiCount == 1 && s.tsunamis.Count == 1 && s.TsunamiTouchesFace(0) &&
                s.water[source] > 40f && s.alerts.Count == 2 && s.alerts[1].text.Contains("Tsunami déclenché"),
                "Fast tsunami did not displace water and announce a visible wave");
            var wave = s.tsunamis[0];
            s.StepTsunamis(0.1f);
            s.fastForward = false;
            s.StepTsunamis(0.1f);
            s.fastForward = true;
            s.StepTsunamis(0f);
            Check(s.tsunamis.Count == 1 && Mathf.Approximately(wave.ang, 0.2f), "Pause changed the wave");
            s.StepTsunamis(0.1f);
            Check(s.tsunamis.Count == 1 && s.tsunamis[0] == wave && Mathf.Approximately(wave.ang, 0.3f),
                "Changing simulation speed lost or accelerated the wave");
            Near(water, Weighted(s, s.water), "Fast tsunami water");
            Near(salt, Weighted(s, s.waterState.salt, s.waterState.deposit), "Fast tsunami salt");

            s.ForceTsunami(source);
            s.ForceTsunami(source);
            s.ForceTsunami(source);
            Check(s.tsunamis.Count == 3 && s.tsunamiCount == 3 &&
                s.events[s.events.Count - 1].text.Contains("trois tsunamis"), "Fast tsunami limit ignored");
        }
    }

    static void ImpactWaveAtFastSimulation()
    {
        var grid = new PlanetGrid(32, 300f);
        var normal = new PlanetSim(grid);
        var fast = new PlanetSim(grid) { fastForward = true };
        int source = grid.CellIndex(0, 16, 16);
        foreach (var s in new[] { normal, fast })
        {
            for (int c = 0; c < s.M; c++)
            {
                s.rock[c] = -40f; s.water[c] = 40f;
                s.waterState.salt[c] = 40f * PlanetSim.OceanSalinity;
            }
            s.rainK = s.snowK = s.evapK = s.erosionScale = 0f;
            var asteroid = new Asteroid { size = 1.5f, vel = -grid.Dir[source] };
            typeof(PlanetSim).GetMethod("Impact", Private).Invoke(s, new object[] { source, asteroid, new System.Random(123) });
            Check(s.tsunamis.Count == 1 && s.tsunamiCount == 1 && s.TsunamiVisible,
                "Ocean impact did not create an active wave");
        }
        for (int i = 0; i < 400; i++)
        {
            normal.StepHydro();
            for (int j = 0; j < 10; j++) fast.StepHydro();
            normal.StepTsunamis(0.1f); fast.StepTsunamis(0.1f);
        }
        float maxDifference = 0f, residual = -1f, nearResidual = 0f;
        int residualCell = -1;
        for (int c = 0; c < normal.M; c++)
        {
            maxDifference = Mathf.Max(maxDifference, Mathf.Abs(normal.water[c] - fast.water[c]));
            float excursion = Mathf.Abs(fast.Ground(c) + fast.water[c] - fast.SeaLevel);
            float distance = Vector3.Angle(grid.Dir[source], grid.Dir[c]) * Mathf.Deg2Rad * grid.Radius;
            if (distance < grid.CellSize * 20f) nearResidual = Mathf.Max(nearResidual, excursion);
            if (excursion > residual) { residual = excursion; residualCell = c; }
        }
        Debug.Log("Accelerated impact tsunami maximum residual " + residual +
            " ground=" + fast.Ground(residualCell) + " water=" + fast.water[residualCell] +
            " distance=" + Vector3.Angle(grid.Dir[source], grid.Dir[residualCell]) * Mathf.Deg2Rad * grid.Radius +
            " near=" + nearResidual);
        Check(maxDifference < 0.25f, "Accelerated hydrology distorted the impact tsunami: " + maxDifference);
        Check(nearResidual < 3f, "Impact left a large persistent water ring: " + nearResidual);
    }

    static void TsunamiSaveContinuation(PlanetSim s)
    {
        Check(s.tsunamis.Count > 0, "Save continuation requires an active tsunami");
        var save = typeof(PlanetSim).Assembly.GetType("LivingPlanet.PlanetSave");
        var write = save.GetMethod("WriteObject");
        var read = save.GetMethod("ReadObject");
        var copy = new PlanetSim(s.G);
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                write.Invoke(null, new object[] { writer, s });
                write.Invoke(null, new object[] { writer, s.waterState });
            }
            stream.Position = 0;
            using (var reader = new BinaryReader(stream))
            {
                read.Invoke(null, new object[] { reader, copy, s.M * 8 + 1024, null, null });
                read.Invoke(null, new object[] { reader, copy.waterState, s.M * 8 + 1024, null, null });
            }
        }
        Check(copy.tsunamis.Count == s.tsunamis.Count, "Active tsunami was not restored");
        for (int i = 0; i < 10; i++) { s.StepTsunamis(0.1f); copy.StepTsunamis(0.1f); }
        for (int c = 0; c < s.M; c++)
            Check(Mathf.Abs(s.water[c] - copy.water[c]) < 0.00001f &&
                Mathf.Abs(s.susp[c] - copy.susp[c]) < 0.00001f &&
                Mathf.Abs(s.waterState.salt[c] - copy.waterState.salt[c]) < 0.00001f,
                "Active tsunami diverged after saving at cell " + c);

        string[] missing = { "tsunamiBase", "tsunamiMomentum", "tsunamiActive", "tsunamiAccum", "outD", "debugFactors" };
        var fields = (FieldInfo[])save.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { typeof(PlanetSim) });
        var writeValue = save.GetMethod("WriteValue", BindingFlags.Static | BindingFlags.NonPublic);
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                writer.Write(fields.Length - missing.Length);
                foreach (var field in fields)
                {
                    if (Array.IndexOf(missing, field.Name) >= 0) continue;
                    writer.Write(field.Name);
                    writeValue.Invoke(null, new object[] { writer, field.FieldType, field.GetValue(s) });
                }
            }
            stream.Position = 0;
            using (var reader = new BinaryReader(stream))
            {
                var legacy = new PlanetSim(s.G);
                read.Invoke(null, new object[] { reader, legacy, s.M * 8 + 1024, missing, null });
                foreach (float factor in legacy.debugFactors)
                    Check(factor == 1f, "An old save did not retain the default debug settings");
            }
        }
    }

    static void TsunamiHydroStability()
    {
        var g = new PlanetGrid(64, 600f);
        var s = new PlanetSim(g);
        s.ApplyAge(4.5f);
        s.Generate(920332882);
        var random = new System.Random(123);
        for (int i = 0; i < 7 * PlanetSim.TicksPerYear; i++)
        {
            s.StepClimate(); s.StepOcean(1000f); s.StepHydro(); s.StepGroundwater();
            s.StepIce(random); s.StepGeology(); s.StepLithification();
            s.StepTectonics(1000f); s.StepCoastline(); s.tick++;
        }
        s.rainK = s.snowK = s.evapK = 0f;
        int source = -1;
        for (int c = 0; c < s.M; c++)
        {
            s.temp[c] = 0f;
            if (source < 0 && s.IsOcean(c) && s.water[c] > 30f) source = c;
        }
        double water = Weighted(s, s.water, s.snow);
        double salt = Weighted(s, s.waterState.salt, s.waterState.deposit);
        double sediment = Weighted(s, s.rock, s.sed, s.susp);
        Check(source >= 0 && s.SpawnTsunami(source, 7f), "Could not start stability-test tsunami");
        var excursions = new System.Collections.Generic.List<float>();
        for (int i = 0; i < 400; i++)
        {
            s.StepHydro(); s.StepTsunamis(0.23f); s.StepCoastline();
            if (i % 25 != 0) continue;
            excursions.Clear();
            for (int c = 0; c < s.M; c++)
                if (s.IsOcean(c)) excursions.Add(Mathf.Abs(s.Ground(c) + s.water[c] - s.SeaLevel));
            excursions.Sort();
            float p99 = excursions[(int)(excursions.Count * 0.99f)];
            float maximum = excursions[excursions.Count - 1];
            Check(p99 < 35f && maximum < 80f,
                "Tsunami/hydrology instability at tick " + i + ": p99=" + p99 + ", max=" + maximum);
        }
        Near(water, Weighted(s, s.water, s.snow), "Coupled tsunami water");
        Near(salt, Weighted(s, s.waterState.salt, s.waterState.deposit), "Coupled tsunami salt");
        Near(sediment, Weighted(s, s.rock, s.sed, s.susp), "Coupled tsunami sediment");
    }

    static PlanetSim SettlingPlanet(out int source)
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        s.ApplyAge(4.5f);
        s.Generate(920332882);
        var random = new System.Random(123);
        for (int i = 0; i < 3 * PlanetSim.TicksPerYear; i++)
        {
            s.StepClimate(); s.StepOcean(1000f); s.StepHydro(); s.StepGroundwater();
            s.StepIce(random); s.StepGeology(); s.StepLithification();
            s.StepTectonics(1000f); s.StepCoastline(); s.tick++;
        }
        s.rainK = s.snowK = s.evapK = 0f;
        source = -1;
        float best = float.MaxValue;
        for (int c = 0; c < s.M; c++)
        {
            s.temp[c] = 0f;
            if (!s.IsOcean(c) || s.water[c] < 20f) continue;
            // L'océan le plus proche d'une terre émergée donne un tsunami qui atteint les côtes.
            float distance = float.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                int n = s.G.Nbr[c * 4 + k];
                if (n >= 0 && !s.IsOcean(n)) distance = 0f;
            }
            if (distance < best) { best = distance; source = c; }
        }
        return s;
    }

    static void TsunamiLandSettling(int hydroPerStep)
    {
        int source;
        var s = SettlingPlanet(out source);
        s.fastForward = hydroPerStep > 1;
        var before = (float[])s.water.Clone();
        float seaBefore = s.SeaLevel;
        Check(source >= 0 && s.SpawnTsunami(source, 9f), "Could not start settling tsunami");
        float time = 0f;
        while (s.tsunamis.Count > 0 && time < 400f)
        {
            for (int j = 0; j < hydroPerStep; j++) { s.StepHydro(); s.StepCoastline(); }
            s.StepTsunamis(0.1f);
            time += 0.1f;
        }
        Check(s.tsunamis.Count == 0 && s.TsunamiVisible, "Tsunami did not reach its final fade");
        s.StepTsunamis(4f);
        Check(!s.TsunamiVisible, "Tsunami remained visible after fading");
        for (int phase = 0; phase < 5; phase++)
        {
            double landExcess = 0d, seaExcess = 0d;
            float maxLand = 0f, maxSea = 0f;
            for (int c = 0; c < s.M; c++)
            {
                float rise = s.water[c] - before[c];
                if (s.Ground(c) > seaBefore + 0.5f)
                {
                    if (rise > 0f) landExcess += rise * (double)s.G.Area[c];
                    maxLand = Mathf.Max(maxLand, rise);
                }
                else if (s.IsOcean(c)) maxSea = Mathf.Max(maxSea, Mathf.Abs(s.Ground(c) + s.water[c] - s.SeaLevel));
            }
            int hills = 0, wet = 0; float maxDrop = 0f; double hillVol = 0d;
            for (int c = 0; c < s.M; c++)
            {
                if (s.Ground(c) <= seaBefore + 0.5f || s.water[c] - before[c] < 0.05f) continue;
                wet++;
                float surface = s.Ground(c) + s.water[c], low = surface;
                for (int k = 0; k < 4; k++)
                {
                    int n = s.G.Nbr[c * 4 + k];
                    if (n >= 0) low = Mathf.Min(low, s.Ground(n) + s.water[n]);
                }
                float drop = Mathf.Min(surface - low, s.water[c]);
                if (drop > 0.05f) { hills++; hillVol += drop * (double)s.G.Area[c]; maxDrop = Mathf.Max(maxDrop, drop); }
            }
            Debug.Log("HILLS hydro/step=" + hydroPerStep + " phase=" + phase + " wet=" + wet + " hills=" + hills +
                " vol=" + hillVol.ToString("F1") + " maxDrop=" + maxDrop.ToString("F2") + " active=" + s.tsunamis.Count);
            if (phase == 0) Check(maxDrop < 0.3f, "Tsunami left a water hill on land (hydro/step=" + hydroPerStep + ", t=" + time.ToString("F1") + "): " + maxDrop);
            Debug.Log("SETTLING hydro/step=" + hydroPerStep + " phase=" + phase + " time=" + time.ToString("F1") +
                " landExcess=" + landExcess.ToString("F1") + " maxLandRise=" + maxLand.ToString("F2") + " maxSea=" + maxSea.ToString("F2"));
            for (int i = 0; i < 100; i++) { s.StepHydro(); s.StepCoastline(); }
        }
    }

    public static void RunTsunamiSettling()
    {
        TsunamiLandSettling(1);
        TsunamiLandSettling(20);
    }

    static void CoastlineWaterLevel()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        for (int c = 0; c < s.M; c++) { s.rock[c] = -10f; s.water[c] = 12f; }
        int coast = s.G.CellIndex(0, 5, 5);
        s.rock[coast] = 1f; s.water[coast] = 0f;
        double water = Weighted(s, s.water);
        double salt = Weighted(s, s.waterState.salt);
        s.StepCoastline();
        Check(s.SeaLevel > 1.9f && !s.IsOcean(coast), "Sea level or dry coastal classification is incorrect");
        s.water[coast] = 1f;
        Check(s.IsOcean(coast), "Flooded coastal cell did not become ocean");
        s.water[coast] = 0f;
        s.StepCoastline();
        Near(water, Weighted(s, s.water), "Coastline water");
        Near(salt, Weighted(s, s.waterState.salt), "Coastline salt");
        for (int c = 0; c < s.M; c++) if (c != coast) s.water[c] = 8f;
        s.StepCoastline();
        Check(s.SeaLevel < -1.9f && !s.IsOcean(coast), "Falling sea level did not expose the coast");
    }

    static void SpeedIndependentPhysics()
    {
        var g = new PlanetGrid(12, 56.25f);
        var normal = new PlanetSim(g);
        var fast = new PlanetSim(g);
        normal.ApplyAge(4.5f); fast.ApplyAge(4.5f);
        normal.Generate(123); fast.Generate(123);
        for (int tick = 0; tick < 80; tick++)
        {
            normal.tick = fast.tick = tick;
            normal.StepOcean(1f); fast.StepOcean(1000f);
            normal.StepTectonics(1f); fast.StepTectonics(1000f);
        }

        for (int c = 0; c < normal.M; c++)
        {
            Check(normal.temp[c] == fast.temp[c] && normal.rock[c] == fast.rock[c] &&
                normal.sed[c] == fast.sed[c] && normal.current[c] == fast.current[c],
                "Simulation changed with selected speed at cell " + c);
        }
    }

    static void EvaporationBalance()
    {
        var g = new PlanetGrid(12, 56.25f);
        int c = g.CellIndex(0, 5, 5);
        var wetAir = new PlanetSim(g);
        for (int i = 0; i < wetAir.M; i++) wetAir.rock[i] = 1f;
        wetAir.kFlow = 0f;
        wetAir.water[c] = 10f; wetAir.gw[c] = 1f; wetAir.temp[c] = 25f;
        wetAir.hum[c] = PlanetSim.Sat(wetAir.temp[c]);
        wetAir.StepHydro(); wetAir.StepGroundwater();
        Check(wetAir.evap[c] == 0f, "Saturated air continued to evaporate water");

        var dryAir = new PlanetSim(g);
        for (int i = 0; i < dryAir.M; i++) dryAir.rock[i] = 1f;
        dryAir.kFlow = 0f;
        dryAir.water[c] = 10f; dryAir.gw[c] = 1f; dryAir.temp[c] = 25f;
        double before = Weighted(dryAir, dryAir.water, dryAir.gw);
        dryAir.StepHydro(); dryAir.StepGroundwater();
        Check(dryAir.evap[c] > 0f && dryAir.evap[c] < 0.02f, "Standing water evaporated too rapidly");
        Near(before, Weighted(dryAir, dryAir.water, dryAir.gw, dryAir.evap), "Surface and groundwater evaporation");

        var sea = new PlanetSim(g);
        for (int i = 0; i < sea.M; i++) sea.rock[i] = 1f;
        sea.rock[c] = -10f; sea.water[c] = 10f; sea.temp[c] = 25f; sea.kFlow = 0f;
        sea.StepHydro();
        Check(sea.evap[c] == 0f, "Ocean evaporated twice");
        sea.tick = 1; sea.advection = 0f;
        float water = sea.water[c];
        sea.StepClimate();
        Check(sea.water[c] < water, "Open ocean did not evaporate into dry air");
        sea.water[c] = water; sea.hum[c] = 0f; sea.seaIce[c] = 6f;
        sea.StepClimate();
        Check(sea.water[c] == water, "Sea ice failed to suppress ocean evaporation");
    }

    static void WindTrapping()
    {
        var g = new PlanetGrid(12, 56.25f);
        var s = new PlanetSim(g);
        int source = g.CellIndex(0, 3, 5);
        int trap = g.Nbr[source * 4 + 1];
        int beyond = g.Nbr[trap * 4 + 1];
        for (int c = 0; c < s.M; c++) s.wind[c] = g.Tan[c * 4 + 1];
        s.sed[source] = 2f; s.mix[source * 4 + PlanetSim.Sand] = 1f;
        s.cover[trap] = 0.9f;
        do
        {
            s.tick++;
        } while (Mathf.Repeat(Mathf.Sin((source + 1) * 31.7f + s.tick * 17.13f) * 15731.743f, 1f) < 0.2f);
        double before = Weighted(s, s.sed);
        typeof(PlanetSim).GetMethod("StepWindErosion", Private).Invoke(s, null);
        Check(s.sed[trap] > 0f && s.sed[beyond] == 0f, "Vegetation did not trap windblown sediment");
        Near(before, Weighted(s, s.sed), "Vegetation-trapped sediment");
        float remaining = s.sed[source];
        s.water[source] = 0.2f;
        typeof(PlanetSim).GetMethod("StepWindErosion", Private).Invoke(s, null);
        Check(s.sed[source] == remaining, "Wind eroded submerged soil");
    }

    static void OceanDepth()
    {
        var grid = new PlanetGrid(32, 150f);
        foreach (int seed in new[] { 123, 357, 987 })
        {
            var s = new PlanetSim(grid);
            s.ApplyAge(4.5f);
            s.Generate(seed);
            double area = 0d, depth = 0d;
            for (int c = 0; c < s.M; c++)
                if (s.Ground(c) < s.SeaLevel)
                {
                    area += grid.Area[c];
                    depth += (s.SeaLevel - s.Ground(c)) * grid.Area[c];
                }
            Check(area > 0d && depth / area > 45d, "Generated oceans are too shallow for seed " + seed);
        }
    }

    static void IcebergVolume()
    {
        var g = new PlanetGrid(12, 56.25f);
        var s = new PlanetSim(g);
        int source = g.CellIndex(0, 0, 2);
        int sea = g.Nbr[source * 4 + 1];
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 1f;
            s.wind[c] = Vector3.ProjectOnPlane(g.Dir[sea] - g.Dir[c], g.Dir[c]).normalized * 40f;
        }
        s.rock[source] = 100f; s.glacier[source] = 25f;
        s.rock[sea] = -10f; s.water[sea] = 10f;
        double geo, water, salt, geoArea, before, saltArea;
        s.MaterialIndices(out geo, out water, out salt, out geoArea, out before, out saltArea);
        s.StepIce(new CalvingRandom(source));
        Check(s.icebergs.Count == 1, "Glacier did not calve");
        for (int i = 0; i < 20; i++) s.StepIce(new System.Random(100 + i));
        Check(s.icebergs.Count > 0 && g.CellFromDir(s.icebergs[0].dir) != source, "Iceberg did not drift");
        double after;
        s.MaterialIndices(out geo, out water, out salt, out geoArea, out after, out saltArea);
        Near(before, after, "Area-weighted iceberg water");

        var old = new PlanetSim(g);
        old.icebergs.Add(new Iceberg { dir = g.Dir[source], size = 0.5f });
        typeof(PlanetSim).GetMethod("MigrateIcebergVolumes", Private).Invoke(old, null);
        double meanArea = 4d * Math.PI * g.Radius * g.Radius / old.M;
        Near(0.5 * g.Area[source] / meanArea, old.icebergs[0].size, "Legacy iceberg volume");
    }

    static PlanetWorld MakeWorld(int speed)
    {
        var go = new GameObject("Clock validation " + speed);
        var world = go.AddComponent<PlanetWorld>();
        world.Grid = new PlanetGrid(12, 56.25f);
        world.Sim = new PlanetSim(world.Grid);
        world.Sim.ApplyAge(4.5f);
        world.Sim.Generate(123);
        world.Eco = new Ecosystem(world.Sim, 123);
        world.Eco.PlantInitial();
        world.Fauna = new Fauna(world);
        world.Fauna.Init();
        world.Sim.onDisturb = world.Eco.Disturb;
        world.Sim.onLightning = c => { if (world.Sim.moist[c] < 0.6f) world.Eco.Ignite(c); };
        world.Sim.onBlastPlant = world.Eco.Blast;
        world.Sim.onBlastFauna = world.Fauna.KillNear;
        world.timeScale = speed;
        var random = typeof(PlanetWorld).Assembly.GetType("LivingPlanet.PlanetRandom");
        typeof(PlanetWorld).GetField("rnd", Private).SetValue(world, Activator.CreateInstance(random, new object[] { 123 }));
        return world;
    }

    static void WorldClock()
    {
        var normal = MakeWorld(1);
        var fast = MakeWorld(1000);
        try
        {
            var speed = typeof(PlanetWorld).GetMethod("StepSpeed", Private);
            speed.Invoke(normal, new object[] { 1 });
            Check(normal.timeScale > 1f && normal.Sim.fastForward, "Fast mode lagged behind its shortcut");
            speed.Invoke(normal, new object[] { -1 });
            Check(normal.timeScale == 1f && !normal.Sim.fastForward, "Normal mode lagged behind its shortcut");
            var step = typeof(PlanetWorld).GetMethod("StepOnce", Private);
            for (int i = 0; i < 30; i++) { step.Invoke(normal, null); step.Invoke(fast, null); }
            Check(normal.Sim.tick == fast.Sim.tick, "Simulation clocks differ");
            for (int c = 0; c < normal.Sim.M; c++)
                Check(normal.Sim.temp[c] == fast.Sim.temp[c] && normal.Sim.water[c] == fast.Sim.water[c] &&
                    normal.Sim.rock[c] == fast.Sim.rock[c] && normal.Sim.animalBreath[c] == fast.Sim.animalBreath[c],
                    "World changed with selected speed at cell " + c);
            for (int sp = 0; sp < Fauna.Count; sp++)
            {
                var a = normal.Fauna.pops[sp]; var b = fast.Fauna.pops[sp];
                Check(a.n == b.n, "Fauna population changed with selected speed");
                for (int i = 0; i < a.n; i++)
                    Check(a.a[i].dir == b.a[i].dir && a.a[i].energy == b.a[i].energy && a.a[i].age == b.a[i].age,
                        "Fauna state changed with selected speed");
            }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(normal.gameObject);
            UnityEngine.Object.DestroyImmediate(fast.gameObject);
        }
    }

    static void LocalPredatorHabitat()
    {
        var world = MakeWorld(1);
        try
        {
            var fauna = world.Fauna;
            var rabbits = fauna.pops[Fauna.Rabbit];
            fauna.pops[Fauna.Deer].n = 0;
            rabbits.n = 1;
            int near = world.Grid.CellIndex(0, 5, 5);
            int far = world.Grid.CellIndex(1, 5, 5);
            rabbits.a[0] = new Animal { dir = world.Grid.Dir[near], cell = near };
            fauna.F.carrion[near] = fauna.F.carrion[far] = 0f;
            var habitat = typeof(Fauna).GetMethod("Habitat", Private);
            Check((bool)habitat.Invoke(fauna, new object[] { Fauna.Wolf, near }), "Nearby prey did not support predators");
            Check(!(bool)habitat.Invoke(fauna, new object[] { Fauna.Wolf, far }), "Distant prey supported local predators");
            rabbits.a[0].dead = true;
            Check(!(bool)habitat.Invoke(fauna, new object[] { Fauna.Wolf, near }), "Dead prey supported local predators");
            fauna.pops[Fauna.Bird].n = 0;
            var fish = fauna.pops[Fauna.Fish];
            fish.n = 1;
            fish.a[0] = new Animal { dir = world.Grid.Dir[near], cell = near };
            world.Sim.SeaLevel = 20f;
            world.Sim.rock[near] = 15f; world.Sim.sed[near] = 0f;
            Check((bool)habitat.Invoke(fauna, new object[] { Fauna.Raptor, near }), "Shallow fish should support raptors");
            world.Sim.rock[near] = 10f;
            Check(!(bool)habitat.Invoke(fauna, new object[] { Fauna.Raptor, near }), "Deep fish supported raptors");
        }
        finally { UnityEngine.Object.DestroyImmediate(world.gameObject); }
    }

    static void SlopeSoilComposition()
    {
        var g = new PlanetGrid(12, 56.25f);
        var s = new PlanetSim(g);
        s.tectonics = false; s.uplift = 0f; s.weathering = 0f; s.kThermal = 0.001f;
        int source = g.CellIndex(0, 0, 2);
        int middle = g.Nbr[source * 4 + 1];
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = 1f; s.sed[c] = 10f;
            s.mix[c * 4 + PlanetSim.Dirt] = 1f;
        }
        s.rock[source] = 100f; s.rock[middle] = 50f;
        s.mix[source * 4 + PlanetSim.Dirt] = 0f;
        s.mix[source * 4 + PlanetSim.Sand] = 1f;
        s.mix[middle * 4 + PlanetSim.Dirt] = 0f;
        s.mix[middle * 4 + PlanetSim.Clay] = 1f;
        double[] before = new double[4];
        for (int c = 0; c < s.M; c++)
            for (int k = 0; k < 4; k++)
                before[k] += s.sed[c] * (double)s.mix[c * 4 + k] * g.Area[c];
        s.StepGeology();
        Check(s.mix[middle * 4 + PlanetSim.Sand] > 0f, "Incoming soil was not mixed into a cell with outflow");
        for (int k = 0; k < 4; k++)
        {
            double after = 0d;
            for (int c = 0; c < s.M; c++) after += s.sed[c] * (double)s.mix[c * 4 + k] * g.Area[c];
            Near(before[k], after, "Area-weighted soil component " + k);
        }
    }

    static void MantleRockTransfers()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        s.tectonics = true; s.kThermal = 0f; s.weathering = 0f;
        // StepGeology en mode tectonique lit les tampons alloués par InitPlates (rockN, orogenyHeightVariance...).
        typeof(PlanetSim).GetMethod("InitPlates", Private).Invoke(s, new object[] { new System.Random(1) });
        s.conv = new float[s.M]; s.rift = new float[s.M];
        int c = s.G.CellIndex(0, 5, 5);
        s.rock[c] = 20f; s.rift[c] = 1f; s.riftSink = 0.00008f;
        double before = (double)s.rock[c] + s.mantleSolid[c] + s.mantleResidual[c];
        for (int i = 0; i < 1000; i++) s.StepGeology();
        double after = (double)s.rock[c] + s.mantleSolid[c] + s.mantleResidual[c];
        Check(s.rock[c] < 19.95f, "Rift failed to lower the crust");
        Check(Math.Abs(before - after) < 0.000001, "Rift transfers lost material: " + before + " -> " + after);
        s.rift[c] = 0f; s.conv[c] = 0.7f; s.tect[c] = 0.5f;
        float rockBefore = s.rock[c];
        for (int i = 0; i < 1000; i++) s.StepGeology();
        after = (double)s.rock[c] + s.mantleSolid[c] + s.mantleResidual[c];
        Check(s.rock[c] > rockBefore, "Convergence failed to uplift the crust");
        Check(Math.Abs(before - after) < 0.000001, "Convergence transfers lost material: " + before + " -> " + after);
    }

    static void FruitResources()
    {
        var world = MakeWorld(1);
        try
        {
            int c = world.Grid.CellIndex(0, 5, 5);
            world.Eco.cellPlant[c] = world.Eco.plants.Count;
            world.Eco.plants.Add(new Plant { cell = c, type = Ecosystem.Berry, size = 1f, health = 1f });
            var fields = world.Fauna.F;
            fields.insects[c] = 0f;
            fields.fruit[c] = 0f;
            var forage = typeof(Fauna).GetMethod("EatForager", Private);
            object[] args = { new Animal { dir = world.Grid.Dir[c], cell = c, energy = 0.1f }, true };
            for (int i = 0; i < 10; i++) forage.Invoke(world.Fauna, args);
            Check(((Animal)args[0]).energy == 0.1f, "Forager ate fruit from an empty stock");
            fields.Step(10f);
            Check(fields.fruit[c] > 0f && fields.fruit[c] <= 1f, "Fruit failed to regenerate within capacity");
            fields.fruit[c] = 0.05f;
            fields.insects[c] = 0f;
            float initialEnergy = ((Animal)args[0]).energy;
            for (int i = 0; i < 100 && fields.fruit[c] > 0f; i++) forage.Invoke(world.Fauna, args);
            Check(fields.fruit[c] == 0f, "Forager did not deplete the available fruit");
            Near(0.2 * 0.05 / 0.12, ((Animal)args[0]).energy - initialEnergy, "Fruit consumption energy");
            var plant = world.Eco.plants[world.Eco.cellPlant[c]];
            plant.state = 1;
            world.Eco.plants[world.Eco.cellPlant[c]] = plant;
            fields.Step(10f);
            Check(fields.fruit[c] == 0f, "Dead plant produced fruit");
        }
        finally { UnityEngine.Object.DestroyImmediate(world.gameObject); }
    }

    static void SedimentTransport(bool moving, bool coast)
    {
        var g = new PlanetGrid(12, 56.25f);
        var s = new PlanetSim(g);
        int c = g.CellIndex(0, 5, 5);
        int n = g.Nbr[c * 4 + 1];
        for (int i = 0; i < s.M; i++) s.rock[i] = 1f;
        s.rock[c] = -10f; s.water[c] = 10f; s.susp[c] = 5f;
        if (!coast) { s.rock[n] = -10f; s.water[n] = 10f; }
        s.current = new Vector3[s.M];
        if (moving) s.current[c] = g.Tan[c * 4 + 1] * 0.8f;
        double before = Solid(s);
        s.StepHydro();
        Check(Math.Abs(before - Solid(s)) < 0.001, "Sediment budget");
        Check(s.susp[c] >= 0f && s.susp[n] >= 0f, "Negative suspended sediment");
        if (moving && !coast) Check(s.susp[n] > 0.2f, "Current did not transport sediment");
        else Check(s.susp[n] < 0.0001f, "Unexpected sediment transport");
        Check(s.susp[c] > 0f, "Ocean sediment settled immediately");
    }

    static void Currents()
    {
        var g = new PlanetGrid(16, 75f);
        var s = new PlanetSim(g);
        Vector3 center = new Vector3(1f, 0.5f, 0f).normalized;
        for (int c = 0; c < s.M; c++)
        {
            s.rock[c] = -10f; s.water[c] = 10f;
            Vector3 radial = Vector3.ProjectOnPlane(center, g.Dir[c]);
            s.wind[c] = radial.sqrMagnitude > 1e-8f ? Vector3.Cross(g.Dir[c], radial).normalized * 0.6f : Vector3.zero;
        }
        for (int i = 0; i < 120; i++) { s.tick = i; s.StepOcean(); }
        double circulation = 0;
        int count = 0;
        for (int c = 0; c < s.M; c++)
        {
            Vector3 v = s.current[c];
            Check(!float.IsNaN(v.x) && !float.IsInfinity(v.x) && v.magnitude <= 1.001f, "Invalid ocean current");
            Check(Math.Abs(Vector3.Dot(v, g.Dir[c])) < 0.001f, "Current is not tangent");
            float distance = Vector3.Angle(center, g.Dir[c]);
            Vector3 radial = Vector3.ProjectOnPlane(center, g.Dir[c]);
            if (distance > 10f && distance < 45f && radial.sqrMagnitude > 1e-8f)
            {
                circulation += Vector3.Dot(v, Vector3.Cross(g.Dir[c], radial).normalized);
                count++;
            }
        }
        Check(circulation / count > 0.05, "Circular wind failed to generate an ocean gyre");
    }

    static void WindVortices()
    {
        var g = new PlanetGrid(16, 75f);
        var s = new PlanetSim(g);
        Vector3 center = new Vector3(1f, 0.5f, 0f).normalized;
        for (int c = 0; c < s.M; c++) s.thOut[c * 4] = Vector3.Dot(g.Dir[c], center);
        typeof(PlanetSim).GetMethod("WindEddies", Private).Invoke(s, null);
        double circulation = 0;
        int count = 0;
        for (int c = 0; c < s.M; c++)
        {
            Vector3 radial = Vector3.ProjectOnPlane(center, g.Dir[c]);
            if (radial.magnitude < 0.3f) continue;
            Vector3 tangent = Vector3.Cross(g.Dir[c], radial).normalized;
            circulation += Vector3.Dot(s.wind[c], tangent);
            Check(Math.Abs(Vector3.Dot(s.wind[c], g.Dir[c])) < 0.0001f, "Wind eddy is not tangent");
            count++;
        }
        Check(circulation / count > 0.02, "Wind potential failed to create circulation");
    }

    static void CloudAdvection()
    {
        var g = new PlanetGrid(12, 56.25f);
        var s = new PlanetSim(g);
        var go = new GameObject("Cloud validation");
        try
        {
            var world = go.AddComponent<PlanetWorld>();
            world.Grid = g; world.Sim = s;
            var view = new PlanetView(world, null);
            int c = g.CellIndex(0, 5, 5);
            Vector3 start = g.Dir[c];
            var type = typeof(PlanetView);
            type.GetField("siteDir", Private).SetValue(view, new[] { start });
            type.GetField("siteCell", Private).SetValue(view, new[] { c });
            type.GetField("siteYaw", Private).SetValue(view, new[] { 10f });
            type.GetField("siteSize", Private).SetValue(view, new[] { 0f });
            type.GetField("siteSt", Private).SetValue(view, new[] { 0f });
            type.GetField("sitePhase", Private).SetValue(view, new[] { 0.25f });
            type.GetField("siteK", Private).SetValue(view, 16);
            for (int i = 0; i < s.M; i++) s.windHigh[i] = Vector3.ProjectOnPlane(Vector3.up, g.Dir[i]).normalized;
            var update = type.GetMethod("UpdateClouds", Private);
            Vector3 camera = -start * (g.Radius + 100f);
            update.Invoke(view, new object[] { camera, 1f });
            var dirs = (Vector3[])type.GetField("siteDir", Private).GetValue(view);
            Check(Vector3.Distance(start, dirs[0]) > 0.001f, "Cloud site did not follow wind");
            Vector3 moving = dirs[0];
            for (int i = 0; i < s.M; i++) s.windHigh[i] = Vector3.ProjectOnPlane(Vector3.forward, g.Dir[i]).normalized;
            update.Invoke(view, new object[] { camera, 1f });
            Check(Vector3.Distance(moving, dirs[0]) > 0.001f, "Cloud site did not follow a changed wind");
            moving = dirs[0];
            view.TimeScale = 0f;
            update.Invoke(view, new object[] { camera, 1f });
            Check(Vector3.Distance(moving, dirs[0]) < 0.000001f, "Cloud moved while paused");
        }
        finally { UnityEngine.Object.DestroyImmediate(go); }
    }

    // Un chenal profond doit évacuer son débit sans que l'eau s'entasse en amont : c'est ce qui noyait les terres
    // derrière chaque fleuve et chaque détroit. Chenal d'une cellule de large entre deux murs, alimenté à un bout
    // et maintenu à 10 de profondeur à l'autre ; on mesure la dénivelée de la surface entre les deux bouts.
    static void DeepChannelCarriesItsFlow()
    {
        const float depth = 10f, inflow = 0.2f;
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        s.SeaLevel = -100f;
        s.erosionScale = 0f;
        for (int c = 0; c < s.M; c++) s.rock[c] = 60f;
        int source = s.G.CellIndex(0, 1, 6), outlet = s.G.CellIndex(0, 10, 6);
        for (int i = 1; i <= 10; i++)
        {
            int c = s.G.CellIndex(0, i, 6);
            s.rock[c] = 0f; s.water[c] = depth;
        }
        // Moyenne sur la fin de l'essai : l'eau profonde garde un léger clapot autour de son régime permanent.
        double sum = 0; float lowest = float.MaxValue, highest = float.MinValue;
        const int ticks = 1200, window = 400;
        for (int tick = 0; tick < ticks; tick++)
        {
            s.water[source] += inflow;
            s.water[outlet] = depth;
            float now = s.water[source] - s.water[outlet];
            s.StepHydro();
            if (tick < ticks - window) continue;
            sum += now; lowest = Mathf.Min(lowest, now); highest = Mathf.Max(highest, now);
        }
        float head = (float)(sum / window);
        Debug.Log("Head along a deep channel carrying " + inflow + " per tick: " + head + " (from " + lowest + " to " + highest + ")");
        Check(head > 0f && highest < 1.5f, "Water piles up behind a deep channel: head " + head + ", up to " + highest);
    }

    // Une étendue profonde dérangée doit revenir au repos, sans clapot entretenu : eau surélevée de 0,2 sur une
    // face entière d'une planète sans relief, puis écart de niveau restant après un long temps.
    static void DeepWaterComesToRest()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        s.SeaLevel = -100f;
        s.erosionScale = 0f;
        int face = s.G.N * s.G.N;
        for (int c = 0; c < s.M; c++) s.water[c] = 10f + (c < face ? 0.2f : 0f);
        double volume = Weighted(s, s.water);
        for (int tick = 0; tick < 1500; tick++) s.StepHydro();
        // 1500 pas en simple précision : on tolère la dérive d'arrondi, pas une fuite.
        Check(Math.Abs(Weighted(s, s.water) - volume) < volume * 1e-4, "Levelling water volume changed: " + volume + " -> " + Weighted(s, s.water));
        float low = float.MaxValue, high = float.MinValue;
        for (int c = 0; c < s.M; c++) { low = Mathf.Min(low, s.water[c]); high = Mathf.Max(high, s.water[c]); }
        Check(high - low < 0.01f, "Deep water keeps sloshing instead of coming to rest: " + (high - low));
    }

    // Eau retenue au-dessus du niveau de la mer après des années de pluie régulière (prélevée sur la mer pour
    // conserver le volume), en épaisseur moyenne sur la planète : ce que les bassins fermés du relief généré
    // accumulent au lieu de le rendre à la mer.
    static float PerchedWater(int seed)
    {
        // Même taille de cellule et même mise à l'échelle du relief que la planète par défaut (128, 1200).
        var s = new PlanetSim(new PlanetGrid(48, 450f));
        s.ApplyAge(4.5f);
        s.MaxHeight *= 2f; s.MountainAmp *= 2f;
        s.Generate(seed);
        const float rain = 0.01f;
        for (int tick = 0; tick < 1500; tick++)
        {
            double wetted = 0, sea = 0;
            for (int c = 0; c < s.M; c++)
                if (s.IsOcean(c)) sea += s.G.Area[c]; else wetted += s.G.Area[c];
            float taken = (float)(rain * wetted / sea);
            for (int c = 0; c < s.M; c++)
                if (s.IsOcean(c)) s.water[c] -= taken; else s.water[c] += rain;
            s.tick = tick;
            s.StepHydro();
            s.StepCoastline();
        }
        double area = 0, perched = 0;
        for (int c = 0; c < s.M; c++)
        {
            area += s.G.Area[c];
            float above = s.Ground(c) + s.water[c] - s.SeaLevel - 1f;
            if (above > 0f) perched += Mathf.Min(above, s.water[c]) * s.G.Area[c];
        }
        return (float)(perched / area);
    }

    static void GeneratedLandDrains()
    {
        foreach (int seed in new[] { 4242, 123, 777 })
        {
            float perched = PerchedWater(seed);
            Debug.Log("Perched water, seed " + seed + ": " + perched);
            Check(perched < 0.3f, "Generated terrain holds too much water above sea level (seed " + seed + "): " + perched);
        }
    }

    // ------------------------------------------------------------------ climat
    // Part de la variance d'un champ expliquée par la latitude seule (bandes de 5°), pondérée par les surfaces :
    // 1 = des bandes pures qui font le tour de la planète, 0 = aucune organisation en bandes.
    static double ZonalShare(PlanetSim s, float[] field, bool seaOnly)
    {
        const int bands = 36;
        var sum = new double[bands]; var weight = new double[bands];
        double total = 0, totalWeight = 0;
        for (int c = 0; c < s.M; c++)
        {
            if (seaOnly && !s.IsOcean(c)) continue;
            int band = Mathf.Clamp((int)((Mathf.Asin(s.G.Dir[c].y) * Mathf.Rad2Deg + 90f) / 5f), 0, bands - 1);
            double a = s.G.Area[c];
            sum[band] += field[c] * a; weight[band] += a;
            total += field[c] * a; totalWeight += a;
        }
        double mean = total / totalWeight, between = 0, variance = 0;
        for (int c = 0; c < s.M; c++)
        {
            if (seaOnly && !s.IsOcean(c)) continue;
            int band = Mathf.Clamp((int)((Mathf.Asin(s.G.Dir[c].y) * Mathf.Rad2Deg + 90f) / 5f), 0, bands - 1);
            double a = s.G.Area[c], zonal = sum[band] / weight[band];
            between += (zonal - mean) * (zonal - mean) * a;
            variance += (field[c] - mean) * (field[c] - mean) * a;
        }
        return variance > 0 ? between / variance : 1d;
    }

    // Distance à la mer en cellules (0 en mer), par propagation depuis les côtes.
    static int[] CoastDistance(PlanetSim s)
    {
        var distance = new int[s.M];
        var queue = new System.Collections.Generic.Queue<int>();
        for (int c = 0; c < s.M; c++)
            if (s.IsOcean(c)) queue.Enqueue(c); else distance[c] = int.MaxValue;
        while (queue.Count > 0)
        {
            int c = queue.Dequeue();
            for (int k = 0; k < 4; k++)
            {
                int n = s.G.Nbr[c * 4 + k];
                if (n < 0 || distance[n] <= distance[c] + 1) continue;
                distance[n] = distance[c] + 1;
                queue.Enqueue(n);
            }
        }
        return distance;
    }

    sealed class ClimateSummary
    {
        public double pressureZonal, seaCloudZonal, inlandRain, coastRain, warmRain, coldRain;
        public double InlandShare { get { return inlandRain / Math.Max(coastRain, 1e-9); } }
        public double WarmShare { get { return warmRain / Math.Max(coldRain, 1e-9); } }
        public override string ToString()
        {
            return "pressure zonal share " + pressureZonal.ToString("F3") + ", sea cloud zonal share " + seaCloudZonal.ToString("F3") +
                ", inland/coast rain " + InlandShare.ToString("F3") + ", warm/cold season rain " + WarmShare.ToString("F3");
        }
    }

    // Planète générée comme en jeu (même taille de cellule que la planète par défaut), mise en régime puis
    // observée pendant un an : ce que le climat donne à voir, résumé en quatre nombres.
    static ClimateSummary ObserveClimate(int seed)
    {
        var s = new PlanetSim(new PlanetGrid(64, 600f));
        s.ApplyAge(4.5f);
        s.MaxHeight *= 2f; s.MountainAmp *= 2f;
        s.Generate(seed);
        var random = new System.Random(seed);
        Action step = () =>
        {
            s.StepClimate(); s.StepOcean();
            if (s.tick % 4 == 0) s.StepClouds();
            s.StepHydro(); s.StepGroundwater();
            s.StepIce(random);
            s.StepCoastline();
            s.tick++;
        };
        s.precipRate = 0.05f;
        for (int i = 0; i < 250; i++) step();
        s.CalibrateMoisture();
        s.precipRate = 0.01f;
        s.tick = 0;
        for (int i = 0; i < 3 * PlanetSim.TicksPerYear; i++) step();

        var result = new ClimateSummary();
        var distance = CoastDistance(s);
        int samples = 0;
        double inlandArea = 0, coastArea = 0;
        for (int i = 0; i < PlanetSim.TicksPerYear; i++)
        {
            step();
            // Été de chaque hémisphère : le soleil est de son côté de l'équateur.
            bool northSummer = s.Declination > 0f;
            for (int c = 0; c < s.M; c++)
            {
                if (distance[c] == 0) continue;
                float latitude = Mathf.Asin(s.G.Dir[c].y) * Mathf.Rad2Deg, absLatitude = Mathf.Abs(latitude);
                if (absLatitude < 25f || absLatitude > 60f) continue;
                double rain = s.rainNow[c] * (double)s.G.Area[c];
                if (latitude > 0f == northSummer) result.warmRain += rain; else result.coldRain += rain;
                if (distance[c] >= 4) { result.inlandRain += rain; inlandArea += s.G.Area[c]; }
                else if (distance[c] <= 2) { result.coastRain += rain; coastArea += s.G.Area[c]; }
            }
            if (s.tick % 5 != 0) continue;
            result.pressureZonal += ZonalShare(s, s.pres, false);
            result.seaCloudZonal += ZonalShare(s, s.cloud, true);
            samples++;
        }
        Check(inlandArea > 0 && coastArea > 0, "Climate test planet has no mid-latitude interior (seed " + seed + ")");
        result.pressureZonal /= samples; result.seaCloudZonal /= samples;
        result.inlandRain /= inlandArea; result.coastRain /= coastArea;
        return result;
    }

    // Le temps qu'il fait ne doit pas se réduire à trois bandes de nuages et de pluie collées aux parallèles et
    // aux côtes : la pression doit porter des centres d'action (pas seulement des ceintures), les nuages en mer
    // ne doivent pas recopier ces ceintures, la pluie doit entrer dans les continents et tomber aussi en été.
    static void ClimateIsNotBanded()
    {
        var seeds = new[] { 4242, 777 };
        var observed = new ClimateSummary[seeds.Length];
        for (int i = 0; i < seeds.Length; i++)
        {
            observed[i] = ObserveClimate(seeds[i]);
            Debug.Log("Climate, seed " + seeds[i] + ": " + observed[i]);
        }
        for (int i = 0; i < seeds.Length; i++)
        {
            int seed = seeds[i];
            ClimateSummary climate = observed[i];
            Check(climate.pressureZonal < 0.65, "Pressure is only latitude belts (seed " + seed + "): " + climate);
            Check(climate.seaCloudZonal < 0.5, "Clouds over the sea are only latitude belts (seed " + seed + "): " + climate);
            Check(climate.InlandShare > 0.3, "Rain does not reach the interior of continents (seed " + seed + "): " + climate);
            Check(climate.WarmShare > 0.65, "Mid-latitude land gets its rain in winter only (seed " + seed + "): " + climate);
        }
    }

    // Une sauvegarde d'avant l'ajout de dépressions n'en contient que quatorze : le vent doit repartir avec le
    // nombre actuel au lieu de lire au-delà des tableaux restaurés.
    static void OldPressureSystemsAreReplaced()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        s.ApplyAge(4.5f);
        s.Generate(123);
        var type = typeof(PlanetSim);
        int current = ((Vector3[])type.GetField("pressDir", Private).GetValue(s)).Length;
        const int saved = 14;
        Check(current != saved, "Test no longer represents an old save: " + current + " pressure systems");
        type.GetField("pressDir", Private).SetValue(s, new Vector3[saved]);
        foreach (string name in new[] { "pressAmp", "pressSgn", "pressRad", "pressBase" })
            type.GetField(name, Private).SetValue(s, new float[saved]);
        foreach (string name in new[] { "pressAge", "pressLife" })
            type.GetField(name, Private).SetValue(s, new int[saved]);
        for (int i = 0; i < 10; i++) { s.StepClimate(); s.tick++; }
        Check(((Vector3[])type.GetField("pressDir", Private).GetValue(s)).Length == current, "Old pressure systems were kept");
        for (int c = 0; c < s.M; c++)
            Check(!float.IsNaN(s.pres[c]) && !float.IsNaN(s.wind[c].x), "Wind is invalid after resuming an old save");
    }

    public static void RunClimate()
    {
        OldPressureSystemsAreReplaced();
        ClimateIsNotBanded();
        Debug.Log("CLIMATE VALIDATION PASSED");
    }

    public static void RunDrainage()
    {
        DeepChannelCarriesItsFlow();
        DeepWaterComesToRest();
        GeneratedLandDrains();
        Debug.Log("DRAINAGE VALIDATION PASSED");
    }

    public static void RunWaterRegressions()
    {
        DiagonalDrainage();
        GroundwaterHeadAndSprings();
        DebugWaterAndAsteroids();
        DebugTsunamiSpeed();
        RunTsunami();
    }

    public static void RunTsunami()
    {
        TsunamiRunup();
        TsunamiOpenSea();
        TsunamiImpactCrater();
        ObliqueImpactCrater();
        FastTsunamiControls();
        ImpactWaveAtFastSimulation();
        TsunamiHydroStability();
        Debug.Log("TSUNAMI VALIDATION PASSED");
    }

    public static void RunEvents()
    {
        var s = new PlanetSim(new PlanetGrid(12, 56.25f));
        s.tectonics = false;
        for (int c = 0; c < s.M; c++) s.rock[c] = 10f;
        var rnd = new System.Random(42);
        float eventDays = 11.99f;
        s.eventDays = () => eventDays;

        s.Quake(0, 6.4f, rnd);
        Check(s.events.Count == 1 && s.alerts.Count == 0, "Moderate earthquake was not recorded quietly");
        Check(s.events[0].year == 1 && s.events[0].day == 12, "Event date is incorrect before year rollover");
        eventDays = 12f;
        s.Quake(0, 6.5f, rnd);
        Check(s.events.Count == 2 && s.alerts.Count == 1, "Strong earthquake did not trigger an alert");
        Check(s.events[0].year == 1 && s.events[0].day == 12 &&
            s.events[1].year == 2 && s.events[1].day == 1 &&
            s.alerts[0].year == 2 && s.alerts[0].day == 1, "Event date changed or did not follow the displayed clock");
        var eventText = typeof(PlanetWorld).GetMethod("EventText", BindingFlags.Static | BindingFlags.NonPublic);
        Check(((string)eventText.Invoke(null, new object[] { s.events[1] })).StartsWith("Année 2 · Jour 1"),
            "Event label does not show its date");
        var iconVisible = typeof(PlanetWorld).GetMethod("EventIconVisible", BindingFlags.Static | BindingFlags.NonPublic);
        Check(!(bool)iconVisible.Invoke(null, new object[] { 0f, 1f, 100f }) &&
            (bool)iconVisible.Invoke(null, new object[] { 10f, 10f, 100f }) &&
            !(bool)iconVisible.Invoke(null, new object[] { 87f, 10f, 100f }),
            "Partially clipped event icons remain visible");
        s.SpawnAsteroid(PlanetSim.AstImpact, 0, rnd, 1.19f);
        Check(s.alerts.Count == 1, "Small asteroid triggered an alert");
        s.SpawnAsteroid(PlanetSim.AstImpact, 0, rnd, 1.2f);
        Check(s.alerts.Count == 2, "Large asteroid did not trigger an alert");
        s.Disaster(1, 0, 0.1f, rnd);
        Check(s.events.Count == 5 && s.alerts.Count == 2, "Manual earthquake was duplicated or alerted");

        var log = typeof(PlanetSim).GetMethod("Log", Private);
        for (int i = 0; i < 110; i++) log.Invoke(s, new object[] { "Event " + i, 0, false });
        Check(s.events.Count == 100 && s.events[0].text == "Event 10", "Event history is not bounded or ordered");
        Check(s.alerts.Count == 2, "Quiet events displaced important alerts");

        var save = typeof(PlanetSim).Assembly.GetType("LivingPlanet.PlanetSave");
        var fields = (FieldInfo[])save.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { typeof(PlanetSim) });
        Check(Array.Exists(fields, f => f.Name == "events") && !Array.Exists(fields, f => f.Name == "alerts"),
            "Transient alerts changed the save format");
        var eventFields = (FieldInfo[])save.GetMethod("Fields", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { typeof(EventMsg) });
        Check(!Array.Exists(eventFields, f => f.Name == "year" || f.Name == "day"), "Event dates changed the save format");
        var copy = new PlanetSim(s.G);
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
                save.GetMethod("WriteObject").Invoke(null, new object[] { writer, s });
            stream.Position = 0;
            using (var reader = new BinaryReader(stream))
                save.GetMethod("ReadObject").Invoke(null, new object[] { reader, copy, s.M * 8 + 1024, null, null });
        }
        Check(copy.events.Count == 100 && copy.alerts.Count == 0, "Event save round trip failed");
        s.ClearTransientEffectsAfterLoad();
        Check(s.events.Count == 0 && s.alerts.Count == 0, "Transient events survived loading");

        var sea = new PlanetSim(s.G);
        sea.tectonics = false;
        for (int c = 0; c < sea.M; c++) { sea.rock[c] = -10f; sea.water[c] = 10f; }
        sea.Quake(0, 6f, rnd);
        Check(sea.tsunamis.Count == 1 && sea.alerts.Exists(e => e.text.Contains("ALERTE TSUNAMI")),
            "Tsunami from a lower-magnitude earthquake did not trigger an alert");
        sea.fastForward = true;
        sea.Quake(0, 6f, rnd);
        sea.Quake(0, 6f, rnd);
        Check(sea.tsunamis.Count == 3 && sea.tsunamiCount == 3 && sea.alerts.Count == 3,
            "Fast undersea earthquakes did not trigger real waves");
        sea.Quake(0, 6f, rnd);
        Check(sea.tsunamiCount == 3 && sea.alerts.Count == 3 && sea.events.Count == 4 &&
            !sea.events[3].text.Contains("ALERTE TSUNAMI"), "Saturated fast earthquake created a false alert");
        var volcanic = new PlanetSim(s.G);
        volcanic.StartVolcano(0, 0.69f);
        volcanic.StartVolcano(1, 0.7f);
        Check(volcanic.events.Count == 2 && volcanic.alerts.Count == 1, "Volcano alert threshold is incorrect");
        for (int i = 0; i < 6; i++) log.Invoke(volcanic, new object[] { "Alert " + i, 0, true });
        Check(volcanic.alerts.Count == 4 && volcanic.alerts[0].text == "Alert 2",
            "Important alerts are not bounded or ordered");
        Debug.Log("EVENT VALIDATION PASSED");
    }

    public static void Run()
    {
        SedimentTransport(true, false);
        SedimentTransport(false, false);
        SedimentTransport(true, true);
        AreaWeightedTransfers();
        DiagonalDrainage();
        GroundwaterHeadAndSprings();
        DebugWaterAndAsteroids();
        DebugTsunamiSpeed();
        TsunamiRunup();
        TsunamiOpenSea();
        TsunamiImpactCrater();
        FastTsunamiControls();
        ImpactWaveAtFastSimulation();
        TsunamiHydroStability();
        CoastlineWaterLevel();
        SpeedIndependentPhysics();
        EvaporationBalance();
        WindTrapping();
        OceanDepth();
        IcebergVolume();
        WorldClock();
        LocalPredatorHabitat();
        SlopeSoilComposition();
        MantleRockTransfers();
        FruitResources();
        WindVortices();
        Currents();
        CloudAdvection();
        DeepChannelCarriesItsFlow();
        DeepWaterComesToRest();
        GeneratedLandDrains();
        OldPressureSystemsAreReplaced();
        ClimateIsNotBanded();
        Debug.Log("FLOW VALIDATION PASSED");
    }
}
