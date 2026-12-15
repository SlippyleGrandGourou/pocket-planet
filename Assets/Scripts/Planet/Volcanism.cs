using System.Collections.Generic;
using UnityEngine;

namespace LivingPlanet
{
    // Éruptions : explosion initiale (cratère, projections qui bâtissent un cône), coulées de lave qui descendent les pentes,
    // panache de cendres emporté par le vent (voir StepWeather) et effondrement final (caldeira) pour les grosses éruptions.
    public sealed partial class PlanetSim
    {
        struct LavaFlow { public int cell, steps; public float vol; public bool rapid; }

        // Les pouvoirs du joueur ont leur propre horloge. Les volcans naturels restent au pas géologique.
        public const int EruptionStepsPerSecond = 10;
        const int RapidSwell = 6 * EruptionStepsPerSecond;
        float eruptionSteps;
        int trackedVolcano = -1;

        readonly List<LavaFlow> lavaFlows = new List<LavaFlow>(64);
        readonly PlanetRandom volRnd = new PlanetRandom(9137);
        internal int VolcanoRandomState { get { return volRnd.State; } set { volRnd.State = value; } }

        public void MaterialIndices(out double geological, out double waterTotal, out double salt)
        {
            double geologicalArea;
            MaterialIndices(out geological, out waterTotal, out salt, out geologicalArea);
        }

        public void MaterialIndices(out double geological, out double waterTotal, out double salt, out double geologicalArea)
        {
            double waterArea, saltArea;
            MaterialIndices(out geological, out waterTotal, out salt, out geologicalArea, out waterArea, out saltArea);
        }

        public void MaterialIndices(out double geological, out double waterTotal, out double salt, out double geologicalArea,
            out double waterArea, out double saltArea)
        {
            geological = 0d; waterTotal = 0d; salt = 0d; geologicalArea = 0d; waterArea = 0d; saltArea = 0d;
            // Normalisation : le poids moyen d'une cellule vaut un.
            double areaScale = M / (4d * System.Math.PI * G.Radius * G.Radius);
            for (int c = 0; c < M; c++)
            {
                double column = (double)rock[c] - magmaInflation[c] + sed[c] + susp[c] + mantleSolid[c] + mantleResidual[c] + magma[c] * MagmaSolidScale;
                for (int layer = 0; layer < SubductionLayerCount; layer++)
                    column += subductionLayers[c * SubductionLayerCount + layer];
                geological += column;
                geologicalArea += column * G.Area[c] * areaScale;
                double waterColumn = water[c] + gw[c] + snow[c] + glacier[c] + seaIce[c] * 0.2f +
                    hum[c] * rainK + (evap == null ? 0f : evap[c]);
                double saltColumn = waterState.salt[c] + waterState.deposit[c];
                waterTotal += waterColumn;
                salt += saltColumn;
                waterArea += waterColumn * G.Area[c] * areaScale;
                saltArea += saltColumn * G.Area[c] * areaScale;
            }
            for (int i = 0; i < lavaFlows.Count; i++)
            {
                geological += lavaFlows[i].vol;
                geologicalArea += lavaFlows[i].vol * G.Area[lavaFlows[i].cell] * areaScale;
            }
            for (int i = 0; i < icebergs.Count; i++)
            {
                waterTotal += icebergs[i].size * 6f * (4d * System.Math.PI * G.Radius * G.Radius / M) / G.Area[G.CellFromDir(icebergs[i].dir)];
                waterArea += icebergs[i].size * 6f;
            }
        }

        public void StartVolcano(int cell) => BeginVolcano(cell, null, player: false, rapid: false);
        public void StartVolcano(int cell, float power) => BeginVolcano(cell, power, player: false, rapid: false);

        public void TriggerVolcano(int cell, float? power = null, bool rapid = true)
            => BeginVolcano(cell, power, player: true, rapid: rapid);

        void BeginVolcano(int cell, float? requestedPower, bool player, bool rapid)
        {
            if (cell < 0 || cell >= M) return;
            for (int i = 0; i < volcanoes.Count; i++)
            {
                if (volcanoes[i].cell != cell) continue;
                if (player)
                {
                    trackedVolcano = cell;
                    Log("Volcan déjà actif (" + Where(cell) + ")", cell, true);
                }
                return;
            }
            float recharge = Mathf.Min(Mathf.Max(0f, 0.9f - magma[cell]), mantleSolid[cell] / MagmaSolidScale);
            if (magma[cell] + recharge < 0.04f)
            {
                Log("Éruption impossible : réservoir magmatique épuisé (" + Where(cell) + ")", cell, true);
                return;
            }
            float power;
            if (requestedPower.HasValue) power = requestedPower.Value;
            else
            {
                float r = (float)volRnd.NextDouble();
                power = Mathf.Clamp(0.15f + 0.85f * r * r * Mathf.Clamp(0.6f + magma[cell], 0.6f, 1.6f), 0.15f, 1f);
            }
            power = Mathf.Clamp01(power * DebugFactor(DebugControl.VolcanoPower));
            mantleSolid[cell] -= recharge * MagmaSolidScale;
            magma[cell] += recharge;
            var v = new Volcano { cell = cell, power = power, rapid = rapid, env = player ? 0.04f : 0f };
            v.total = v.left = Mathf.Max(20, (int)((70 + 230f * power) * DurationScale(v)));
            v.age = -SwellDuration(v);
            volcanoes.Add(v);
            if (player) trackedVolcano = cell;
            newQuakes.Add(new QuakeEvent { dir = G.Dir[cell], mag = 3f + 2f * power });
            Log((rapid ? "Éruption provoquée, montée du magma" : "Le magma monte") + " (" + Where(cell) + ")",
                cell, player || power >= 0.7f);
        }

        public bool TrackedVolcano(out Volcano v, out int pulse, out int pulses)
        {
            for (int i = 0; i < volcanoes.Count; i++)
                if (volcanoes[i].cell == trackedVolcano)
                {
                    v = volcanoes[i];
                    pulses = SwellPulses(v.cell, v.power);
                    pulse = SwellSlot(v, v.age) + 1;
                    return true;
                }
            v = default;
            pulse = pulses = 0;
            return false;
        }

        static int SwellDuration(Volcano v) => v.rapid ? RapidSwell : SwellTicks(v.cell, v.power);
        static float DurationScale(Volcano v) => v.rapid ? 1f : EruptionScale(v.cell, v.power);

        // Montée du magma : plusieurs poussées successives. Chacune gonfle le sol en dôme (inflation de la chambre,
        // sans matière ajoutée) puis retombe en laissant une part de roche solidifiée (soulevée depuis le manteau),
        // ce qui construit montagnes ou îles. La dernière poussée reste gonflée jusqu'à l'explosion (voir StepVolcanoes).
        // L'âge d'un volcan est négatif tant qu'il gonfle ; durée, nombre de poussées et état se déduisent de
        // la cellule, la puissance, l'âge et le mode de déclenchement.
        [System.NonSerialized] float[] domeLift;
        [System.NonSerialized] bool domeDirty;

        static float Hash01(int a, int b, int salt)
        {
            unchecked
            {
                uint x = (uint)(a * 73856093) ^ (uint)(b * 19349663) ^ (uint)(salt * 83492791);
                x ^= x >> 13; x *= 1274126177u; x ^= x >> 16; x *= 2246822519u; x ^= x >> 13;
                return (x & 0xFFFFFF) / 16777216f;
            }
        }

        static int PowerKey(float power) { return (int)(power * 10000f); }

        // De ~40 ticks (quelques semaines) à ~24000 ticks (160 ans), répartis en échelle logarithmique.
        static int SwellTicks(int cell, float power)
        {
            return (int)(40f * Mathf.Exp(Hash01(cell, PowerKey(power), 1) * Mathf.Log(600f)));
        }

        // Durée de l'éruption : de 0,3× à 15× la durée de base (la matière émise reste la même).
        static float EruptionScale(int cell, float power)
        {
            return Mathf.Exp(Mathf.Lerp(Mathf.Log(0.3f), Mathf.Log(15f), Hash01(cell, PowerKey(power), 2)));
        }

        static int SwellPulses(int cell, float power)
        {
            int swell = SwellTicks(cell, power);
            return 2 + (int)(Hash01(cell, PowerKey(power), 3) * 3f) + (swell > 1500 ? 1 : 0);
        }

        float DomePeak(float power) { return G.CellSize * (0.8f + 1.6f * power); }
        static float DomeRadius(float power) { return 4f + 4f * power; }
        static float BuildRadius(float power) { return 6f + 6f * power; }
        float BuildPeak(float power, int pulses) { return G.CellSize * (1.5f + 2.5f * power) * Mathf.Sqrt(pulses - 1); }

        // Hauteur du dôme transitoire (au centre) et fraction de roche déjà construite à un âge donné.
        void SwellState(Volcano v, int age, out float dome, out float build)
        {
            if (age >= 0) { dome = 0f; build = 1f; return; }
            int swell = SwellDuration(v);
            int n = SwellPulses(v.cell, v.power);
            float u = Mathf.Clamp01((age + swell) / (float)swell);
            float x = u * n;
            int k = Mathf.Min((int)x, n - 1);
            float w = x - k;
            bool last = k == n - 1;
            float rise = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(w / 0.55f));
            float fall = last ? 0f : Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((w - 0.7f) / 0.3f));
            float amp = last ? 1f : 0.6f + 0.3f * Hash01(v.cell, PowerKey(v.power), 10 + k);
            dome = DomePeak(v.power) * amp * rise * (1f - fall);
            build = last ? 1f : (k + fall) / (n - 1);
        }

        static int SwellSlot(Volcano v, int age)
        {
            int swell = SwellDuration(v);
            float u = Mathf.Clamp01((age + swell) / (float)swell);
            return Mathf.Min((int)(u * SwellPulses(v.cell, v.power)), SwellPulses(v.cell, v.power) - 1);
        }

        static float DomeShape(float distance, float radius)
        {
            float s = Mathf.Clamp01(distance / radius);
            float k = 1f - s * s;
            return k * k;
        }

        // Même calcul avant et après sauvegarde. Accumuler les deltas laissait des résidus
        // d'arrondi après l'explosion. Seul StepMagma a besoin de cette carte.
        void EnsureDome()
        {
            if (domeLift != null && !domeDirty) return;
            if (domeLift == null) domeLift = new float[M];
            else System.Array.Clear(domeLift, 0, M);
            domeDirty = false;
            for (int i = 0; i < volcanoes.Count; i++)
            {
                var v = volcanoes[i];
                if (v.age >= 0) continue;
                float dome, build;
                SwellState(v, v.age, out dome, out build);
                float radius = DomeRadius(v.power);
                RegionRound(v.cell, radius);
                for (int j = 0; j < regionA.Count; j++)
                    if (regionG[j] < radius) domeLift[regionA[j]] += dome * DomeShape(regionG[j], radius);
            }
        }

        // Fait avancer le gonflement de fromAge à toAge : dôme transitoire (inflation) + roche solidifiée prélevée dans le manteau.
        void MoveDome(Volcano v, int fromAge, int toAge, bool solidify = true)
        {
            domeDirty = true;
            float domeA, buildA, domeB, buildB;
            SwellState(v, fromAge, out domeA, out buildA);
            SwellState(v, toAge, out domeB, out buildB);
            float change = domeB - domeA;
            float buildChange = solidify ? (buildB - buildA) * BuildPeak(v.power, SwellPulses(v.cell, v.power)) : 0f;
            if (change == 0f && buildChange <= 0f) return;
            float radius = DomeRadius(v.power), buildRadius = BuildRadius(v.power);
            RegionRound(v.cell, Mathf.Max(radius, buildRadius));
            float cap = SeaLevel + 0.5f * MaxHeight;
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j];
                if (change != 0f && regionG[j] < radius)
                {
                    float delta = change * DomeShape(regionG[j], radius);
                    rock[c] += delta; magmaInflation[c] += delta;
                }
                if (buildChange > 0f && regionG[j] < buildRadius)
                {
                    float lift = Mathf.Min(buildChange * DomeShape(regionG[j], buildRadius), mantleSolid[c]);
                    lift = Mathf.Min(lift, Mathf.Max(0f, cap - Ground(c)));
                    if (lift <= 0f) continue;
                    rock[c] += lift; mantleSolid[c] -= lift;
                    if (lift >= 0.03f) { rockT[c] = Basalt; ore[c] = 0; }
                }
            }
            terrainDirty = true;
        }

        void ExplodeMessage(Volcano v)
        {
            float explosivity = VolcanoExplosivity(v.cell);
            string kind = explosivity > 0.65f ? "stratovolcan" : (explosivity < 0.35f ? "volcan-bouclier" : "cône de scories");
            Log("Le dôme explose : éruption de " + kind + " (" + Where(v.cell) + ")", v.cell, v.cell == trackedVolcano || v.power >= 0.7f);
        }

        float VolcanoExplosivity(int c)
        {
            float subduction = tectonics && conv != null ? conv[c] : 0f;
            float mantle = (tectonics && rift != null ? rift[c] : 0f) + plumeInf[c];
            float explosive = Mathf.Clamp01(0.2f + 0.8f * subduction / (subduction + mantle + 0.15f));
            return explosive * Mathf.Lerp(1f, 0.3f, Mathf.Clamp01((SeaLevel - Ground(c)) / 25f));
        }

        float VolcanoEnvelope(float prog)
        {
            return prog < 0.12f ? prog / 0.12f : Mathf.Exp(-(prog - 0.12f) * 2.2f);
        }

        void StepVolcanoes() => AdvanceVolcanoes(rapid: false);

        internal void ValidateEruptionClock()
        {
            if (!(eruptionSteps >= 0f && eruptionSteps < 1f) || trackedVolcano < -1 || trackedVolcano >= M)
                throw new System.IO.InvalidDataException("Suivi volcanique invalide.");
        }

        public void StepPlayerEruptions(float dt)
        {
            if (!(dt > 0f) || float.IsInfinity(dt)) return;
            if (!volcanoes.Exists(v => v.rapid) && !lavaFlows.Exists(f => f.rapid))
            {
                eruptionSteps = 0f;
                return;
            }
            eruptionSteps += dt * EruptionStepsPerSecond;
            int steps = Mathf.FloorToInt(eruptionSteps);
            eruptionSteps -= steps;
            for (int i = 0; i < steps; i++) AdvanceVolcanoes(rapid: true);
        }

        void AdvanceVolcanoes(bool rapid)
        {
            for (int i = volcanoes.Count - 1; i >= 0; i--)
            {
                var v = volcanoes[i];
                if (v.rapid != rapid) continue;
                int vc = v.cell;
                float domePeak = 0f;
                if (v.age < 0)
                {
                    if (magma[vc] < 0.04f)
                    {
                        MoveDome(v, v.age, 0, false);
                        if (trackedVolcano == vc)
                        {
                            trackedVolcano = -1;
                            Log("Montée interrompue, réservoir épuisé (" + Where(vc) + ")", vc, true);
                        }
                        volcanoes.RemoveAt(i);
                        continue;
                    }
                    float domeNow, buildNow;
                    SwellState(v, v.age, out domeNow, out buildNow);
                    domePeak = domeNow;
                    int slotBefore = SwellSlot(v, v.age);
                    MoveDome(v, v.age, v.age + 1);
                    v.age++;
                    if (v.age < 0)
                    {
                        if (SwellSlot(v, v.age) != slotBefore)
                        {
                            newQuakes.Add(new QuakeEvent { dir = G.Dir[vc], mag = 2.5f + 1.5f * v.power });
                            Log("Nouvelle poussée de magma sous " + Where(vc), vc, false);
                        }
                        // Le volcan fume en continu et lance des jets de gaz et de cendres de temps à autre,
                        // de plus en plus souvent à mesure que la pression monte.
                        float pressure = 1f + v.age / (float)SwellDuration(v);
                        bool jet = Hash01(vc, (v.age + 1000000) / 8, 20) < 0.03f + 0.12f * pressure * pressure;
                        v.env = 0.04f + 0.04f * pressure + (jet ? 0.12f + 0.2f * v.power : 0f);
                        if (jet) ash[vc] = Mathf.Min(2f, ash[vc] + 0.05f);
                        volcanoes[i] = v; terrainDirty = true; continue;
                    }
                    newQuakes.Add(new QuakeEvent { dir = G.Dir[vc], mag = 4f + 2.5f * v.power });
                    ExplodeMessage(v);
                }
                float prog = v.age / (float)v.total;
                float env = VolcanoEnvelope(prog);
                float pw = v.power;
                float explosive = VolcanoExplosivity(vc);
                v.env = env;
                terrainDirty = true;

                // Le dôme éclate toujours : même un volcan effusif ouvre un cratère sommital.
                if (v.age == 0)
                {
                    // Plus l'explosion est forte, plus un flanc entier peut s'effondrer avant l'explosion (Mont Saint Helens).
                    if (volRnd.NextDouble() < 0.08f + 0.6f * pw * explosive) FlankCollapse(vc, pw);
                    Blast(vc, Mathf.Max(pw * explosive, 0.25f * pw), domePeak, explosive);
                }

                float draw = Mathf.Min(magma[vc], 0.012f * (0.4f + pw) * env / DurationScale(v));
                magma[vc] -= draw;
                float erupted = draw * MagmaSolidScale;
                float tephra = erupted * explosive * 0.55f;
                // La part pyroclastique est prélevée sur les cendres et ne redevient pas de la lave.
                float lavaVolume = erupted - tephra;
                // Effondrement de la colonne éruptive : une part des retombées dévale les pentes en coulée pyroclastique.
                if (tephra > 0f && explosive > 0.5f && env > 0.4f && volRnd.NextDouble() < 0.04)
                {
                    float column = tephra * 0.5f;
                    tephra -= column;
                    PyroclasticFlows(vc, column * G.Area[vc], Vector3.zero);
                }
                if (tephra > 0f)
                {
                    int rad = 1 + (int)(3f * pw * explosive);
                    RegionRound(vc, rad);
                    float wsum = 0f;
                    for (int j = 1; j < regionA.Count; j++) { if (regionG[j] > rad) continue; float f = 1f - regionG[j] / (rad + 1f); wsum += f * f; }
                    if (wsum > 0f)
                        for (int j = 1; j < regionA.Count; j++)
                        {
                            if (regionG[j] > rad) continue;
                            float dn = regionG[j] / (rad + 1f);
                            float w = (1f - dn) * (1f - dn) / wsum;
                            int destination = regionA[j];
                            DepositTephra(destination, tephra * w * G.Area[vc] / G.Area[destination], dn);
                        }
                    else rock[vc] += tephra;
                }

                float edifice = lavaVolume * Mathf.Lerp(0.3f, 0.75f, explosive);
                DepositVolcanicEdifice(vc, edifice, explosive, pw);
                rockT[vc] = Basalt; ore[vc] = 0;
                lava[vc] = 1f;

                // Les coulées partent du sommet ou d'un évent de flanc, et déforment le terrain en s'écoulant.
                float flow = lavaVolume - edifice;
                int vent = vc;
                if (volRnd.NextDouble() < 0.35)
                    for (int s = 0, hops = 1 + volRnd.Next(3); s < hops; s++)
                    {
                        int n = G.Nbr[vent * 4 + volRnd.Next(4)];
                        if (n >= 0) vent = n;
                    }
                if (flow > 0f && lavaFlows.Count < 96)
                    lavaFlows.Add(new LavaFlow { rapid = rapid, cell = vent, steps = 0, vol = flow * G.Area[vc] / G.Area[vent] });
                else DepositVolcanicEdifice(vc, flow, explosive, pw);

                v.age++;
                v.left--;

                if (v.left <= 0 || magma[vc] < 0.04f)
                {
                    float caldera = pw * Mathf.Lerp(0.5f, 1f, explosive);
                    if (caldera > 0.2f) Collapse(vc, caldera);
                    if (trackedVolcano == vc) trackedVolcano = -1;
                    volcanoes.RemoveAt(i);
                }
                else volcanoes[i] = v;
            }
            StepLavaFlows(rapid);
        }

        void DepositVolcanicEdifice(int center, float amount, float explosive, float power)
        {
            if (amount <= 0f) return;
            Vector3 position = G.Dir[center];
            Vector3 east = Vector3.Cross(Vector3.up, position);
            if (east.sqrMagnitude < 1e-6f) east = Vector3.Cross(Vector3.right, position);
            east.Normalize();
            Vector3 north = Vector3.Cross(position, east);
            float angle = EpochValue(center, 0, 211) * 2f * Mathf.PI;
            Vector3 along = east * Mathf.Cos(angle) + north * Mathf.Sin(angle);
            Vector3 across = Vector3.Cross(position, along);
            float radius = Mathf.Lerp(5f, 3.2f, explosive) * Mathf.Lerp(0.8f, 1f, power);
            RegionRound(center, radius * 1.5f);
            double weightSum = 0d;
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j];
                float weight = VolcanicFootprintWeight(G.Dir[c], along, across, regionG[j], radius, angle);
                weightSum += weight * G.Area[c];
            }
            if (weightSum <= 0d)
                throw new System.InvalidOperationException("Empreinte volcanique vide.");
            double volume = amount * (double)G.Area[center];
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j];
                float weight = VolcanicFootprintWeight(G.Dir[c], along, across, regionG[j], radius, angle);
                if (weight <= 0f) continue;
                float deposit = (float)(volume * weight / weightSum);
                rock[c] += deposit;
                if (deposit >= 0.03f) { rockT[c] = Basalt; ore[c] = 0; }
            }
        }

        static float VolcanicFootprintWeight(Vector3 direction, Vector3 along, Vector3 across, float distance, float radius, float angle)
        {
            float x = Vector3.Dot(direction, along), y = Vector3.Dot(direction, across);
            float length = Mathf.Sqrt(x * x + y * y);
            float scale = length > 1e-6f ? distance / length : 0f;
            x *= scale; y *= scale;
            float noise = Noise.Perlin(x * 0.55f + angle, y * 0.55f - angle, angle * 0.7f);
            float ellipticalDistance = Mathf.Sqrt(x * x / 1.44f + y * y / 0.64f);
            float edge = Mathf.Max(0f, 1f - ellipticalDistance / (radius * Mathf.Clamp(1f + 0.22f * noise, 0.75f, 1.25f)));
            float azimuth = Mathf.Atan2(y, x);
            float branch = 0.5f + 0.5f * Mathf.Cos(3f * azimuth + angle + 0.6f * Mathf.Sin(2f * azimuth - angle));
            float foothill = Mathf.Exp(-Mathf.Pow((ellipticalDistance / radius - 0.62f) / 0.22f, 2f));
            float flank = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(distance / (radius * 0.3f)));
            // Évent creux : sans ça, le dépôt (maximal au centre via "edge") remplit le cratère/la caldeira à
            // chaque pas de l'éruption aussi vite qu'il se creuse, qui finit donc toujours comblé. On réduit
            // fortement le dépôt tout près du sommet (même zone que la transition "flank" ci-dessus) pour que
            // la matière s'accumule plutôt sur les flancs/le rebord, laissant un évent visible en permanence.
            float hollow = Mathf.SmoothStep(0.12f, 1f, Mathf.Clamp01(distance / (radius * 0.3f)));
            return hollow * edge * (edge * Mathf.Lerp(1f, 0.35f + 1.3f * branch * branch, flank) +
                0.55f * foothill * branch * branch) * Mathf.Clamp(1f + 0.35f * noise, 0.65f, 1.35f);
        }

        // Le matériau excavé est redistribué entre le rebord et la couverture d'éjectas.
        void Blast(int vc, float pw, float domePeak = 0f, float explosive = 0f)
        {
            int cr = 1 + (int)(2f * pw);
            int rad = cr + 2 + (int)(3f * pw);
            // Le cratère s'enfonce d'autant plus que le dôme qui vient d'éclater était haut.
            float depth = Mathf.Max(1f + 5f * pw * pw, 0.5f * domePeak);
            // Onde de choc visible (anneau qui s'étend puis s'efface, voir DrawAsteroids/PlanetViewFx), réutilisant
            // le même système d'effet que les explosions d'astéroïdes pour une explosion volcanique cohérente.
            Vector3 bn = G.Dir[vc];
            AddFx(bn * (G.Radius + Mathf.Max(0f, Ground(vc))), bn, AstBlast, G.CellSize * (rad + 2f), 1.6f + 1.3f * pw);
            RegionRound(vc, rad);
            float excavated = 0f, wsum = 0f, rimSum = 0f;
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j]; float d = regionG[j];
                if (d > rad) continue;
                if (d <= cr)
                {
                    float x = d / (cr + 1f);
                    float cut = depth * (1f - x * x);
                    float take = Mathf.Min(cut, Mathf.Max(0f, Ground(c) - (SeaLevel - MaxHeight)));
                    float fromSed = Mathf.Min(sed[c], take);
                    sed[c] -= fromSed; rock[c] -= take - fromSed;
                    excavated += take * G.Area[c];
                    scar[c] = 1f; lava[c] = 1f; ash[c] = Mathf.Min(2f, ash[c] + 0.8f);
                    if (onDisturb != null) onDisturb(c);
                    if (onBlastPlant != null) onBlastPlant(c);
                }
                else
                {
                    float f = 1f - (d - cr) / (rad - cr + 1f);
                    wsum += f * f;
                    if (d <= cr + 1f) rimSum += 1f;
                }
            }
            if (wsum <= 0f) { rock[vc] += excavated / G.Area[vc]; return; }
            float rim = rimSum > 0f ? excavated * 0.25f : 0f;
            float blanket = excavated - rim;
            // Les explosifs envoient une part des retombées en coulées pyroclastiques qui dévalent les pentes.
            float pyro = blanket * Mathf.Clamp01((explosive - 0.3f) * 1.1f) * 0.5f;
            blanket -= pyro;
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j]; float d = regionG[j];
                if (d > rad || d <= cr) continue;
                float f = 1f - (d - cr) / (rad - cr + 1f);
                float a = blanket * f * f / (wsum * G.Area[c]);
                // le rebord du cratère se soulève (bande géométrique juste après cr) ; le reste forme des couches de tephra, de blocs et de cendres
                if (d <= cr + 1f) rock[c] += rim / (rimSum * G.Area[c]);
                DepositTephra(c, a, 1f - f);
                if (onBlastPlant != null && f > 0.5f) onBlastPlant(c);
                if (onBlastFauna != null && f > 0.55f && (j & 3) == 0) onBlastFauna(G.Dir[c], 0.03f);
                ash[c] = Mathf.Min(2f, ash[c] + 0.5f * f);
            }
            rockT[vc] = Basalt; ore[vc] = 0;
            terrainDirty = true;
            if (pyro > 0f) PyroclasticFlows(vc, pyro, Vector3.zero);
            if (pw > 0.5f) Log("Cratère d'explosion de " + (cr * 2 + 1) + " cellules (" + Where(vc) + ")", vc);
        }

        // Coulées pyroclastiques : langues de cendres et de blocs qui dévalent les pentes (avec de l'inertie : elles
        // franchissent de petites bosses), brûlent la vie sur leur passage, comblent les creux et s'arrêtent à la mer.
        // La matière vient des retombées de l'explosion et est intégralement redéposée.
        void PyroclasticFlows(int vc, float volume, Vector3 bias)
        {
            if (volume <= 0f) return;
            int tongues = 3 + volRnd.Next(4);
            for (int t = 0; t < tongues; t++)
            {
                float vol = volume / tongues;
                int cur = vc, prev = -1;
                int maxSteps = 10 + volRnd.Next(14);
                for (int step = 0; step < maxSteps && vol > 1e-5f; step++)
                {
                    float gc = Ground(cur);
                    int next = -1; float bestScore = float.MaxValue;
                    for (int k = 0; k < 4; k++)
                    {
                        int n = G.Nbr[cur * 4 + k];
                        if (n < 0 || n == prev) continue;
                        float score = Ground(n) - gc + (float)volRnd.NextDouble() * 2.5f;
                        if (step < 2 && bias.sqrMagnitude > 0f)
                            score -= 6f * Vector3.Dot(bias.normalized, (G.Dir[n] - G.Dir[cur]).normalized);
                        if (score < bestScore) { bestScore = score; next = n; }
                    }
                    if (next < 0) break;
                    bool sea = Ground(next) < SeaLevel;
                    bool flat = Ground(next) >= gc - 0.3f;
                    float dep = sea ? vol : vol * (flat ? 0.35f : 0.12f);
                    if (step == maxSteps - 1) dep = vol;
                    DepositTephra(next, dep / G.Area[next], 0.3f);
                    vol -= dep;
                    ash[next] = Mathf.Min(2f, ash[next] + 0.6f);
                    scar[next] = Mathf.Max(scar[next], 0.9f);
                    if (onDisturb != null) onDisturb(next);
                    if (onBlastPlant != null) onBlastPlant(next);
                    if (onBlastFauna != null && (step & 1) == 0) onBlastFauna(G.Dir[next], 0.05f);
                    prev = cur; cur = next;
                    if (sea) break;
                }
                if (vol > 0f) DepositTephra(cur, vol / G.Area[cur], 0.3f);
            }
            terrainDirty = true;
        }

        // Effondrement de flanc (comme le Mont Saint Helens) : un secteur de l'édifice se détache, laisse un cratère
        // ouvert en fer à cheval, et s'écoule en avalanche de débris bosselée dans la même direction, accompagnée d'une
        // part de coulées pyroclastiques. La matière retirée est intégralement redéposée.
        bool FlankCollapse(int vc, float pw)
        {
            float radius = 3.5f + 4f * pw, reach = radius + 3f + 7f * pw;
            RegionRound(vc, reach);
            Vector3 pos = G.Dir[vc];
            Vector3 east = Vector3.Cross(Vector3.up, pos);
            if (east.sqrMagnitude < 1e-6f) east = Vector3.Cross(Vector3.right, pos);
            east.Normalize();
            Vector3 north = Vector3.Cross(pos, east);
            float a0 = (float)volRnd.NextDouble() * 2f * Mathf.PI;
            float half = 0.7f + 0.35f * (float)volRnd.NextDouble();
            float edge = 0f; int edgeCount = 0;
            for (int j = 0; j < regionA.Count; j++)
                if (regionG[j] >= radius - 1f && regionG[j] <= radius + 1f) { edge += Ground(regionA[j]); edgeCount++; }
            if (edgeCount == 0) return false;
            edge /= edgeCount;

            var src = new List<int>(); var take = new List<float>();
            var dst = new List<int>(); var weight = new List<float>();
            float volume = 0f, weightSum = 0f;
            for (int j = 0; j < regionA.Count; j++)
            {
                int c = regionA[j]; float d = regionG[j];
                if (d > reach) continue;
                float diff = 0f;
                if (d > 0.01f)
                {
                    Vector3 v = G.Dir[c] - pos;
                    float angle = Mathf.Atan2(Vector3.Dot(v, north), Vector3.Dot(v, east));
                    diff = Mathf.Abs(Mathf.DeltaAngle(angle * Mathf.Rad2Deg, a0 * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
                }
                if (d <= radius)
                {
                    if (diff > half) continue;
                    float taper = Mathf.Cos(diff / half * Mathf.PI * 0.5f);
                    float t = Mathf.Min(0.85f * Mathf.Max(0f, Ground(c) - edge) * taper, Mathf.Max(0f, Ground(c) - (SeaLevel - MaxHeight)));
                    if (t <= 0.05f) continue;
                    src.Add(c); take.Add(t); volume += t * G.Area[c];
                }
                else if (diff <= half * 1.15f)
                {
                    float w = (1f - (d - radius) / (reach - radius + 1f)) * (0.3f + 1.4f * (float)volRnd.NextDouble());
                    dst.Add(c); weight.Add(w); weightSum += w * G.Area[c];
                }
            }
            if (src.Count < 3 || dst.Count == 0 || volume < 3f * G.Area[vc]) return false;
            for (int i = 0; i < src.Count; i++)
            {
                int c = src[i];
                float fromSed = Mathf.Min(sed[c], take[i]);
                sed[c] -= fromSed; rock[c] -= take[i] - fromSed;
                scar[c] = 1f; ash[c] = Mathf.Min(2f, ash[c] + 0.4f);
                if (onDisturb != null) onDisturb(c);
                if (onBlastPlant != null) onBlastPlant(c);
            }
            float debris = volume * 0.75f;
            for (int i = 0; i < dst.Count; i++)
            {
                int c = dst[i];
                sed[c] += debris * weight[i] / weightSum;
                scar[c] = Mathf.Max(scar[c], 0.8f);
                if (onDisturb != null) onDisturb(c);
                if (onBlastPlant != null) onBlastPlant(c);
            }
            slideCount++;
            terrainDirty = true;
            newQuakes.Add(new QuakeEvent { dir = pos, mag = 5f + 1.5f * pw });
            Log("Le flanc du volcan s'effondre en avalanche de débris (" + Where(vc) + ")", vc, true);
            PyroclasticFlows(vc, volume * 0.25f, north * Mathf.Sin(a0) + east * Mathf.Cos(a0));
            return true;
        }

        void DepositTephra(int c, float amt, float dn)
        {
            if (amt <= 0f) return;
            float dirt = 0.15f + 0.45f * dn, sand = 0.25f, grav = 0.05f + 0.5f * (1f - dn), clay = 0.1f;
            float s = dirt + sand + grav + clay;
            AddSoil(c, amt, dirt / s, sand / s, grav / s, clay / s);
            if (rock[c] + sed[c] > SeaLevel) fert[c] = Mathf.Min(1f, fert[c] + amt * 0.6f * dn);
            scar[c] = Mathf.Max(scar[c], 0.5f);
            if (onDisturb != null && amt > 0.02f) onDisturb(c);
        }

        // la chambre magmatique vidée : le terrain s'affaisse en une caldeira
        void Collapse(int vc, float pw)
        {
            int r = 1 + (int)(3f * pw);
            RegionRound(vc, r);
            float depth = Mathf.Max(1.5f * pw, 0.6f * G.CellSize * pw);
            for (int j = 0; j < regionA.Count; j++)
            {
                if (regionG[j] > r) continue;
                float f = 1f - regionG[j] / (r + 1f);
                int c = regionA[j];
                float collapsed = Mathf.Min(depth * f * f, Mathf.Max(0f, Ground(c) - (SeaLevel - MaxHeight)));
                rock[c] -= collapsed;
                mantleSolid[c] += collapsed;
                scar[c] = 1f;
                if (onDisturb != null) onDisturb(c);
            }
            terrainDirty = true;
        }

        void StepLavaFlows(bool rapid)
        {
            for (int i = lavaFlows.Count - 1; i >= 0; i--)
            {
                var f = lavaFlows[i];
                if (f.rapid != rapid) continue;
                bool alive = true;
                for (int m = 0; m < 2 && alive; m++)
                {
                    int cur = f.cell;
                    float dep = f.vol * 0.22f;
                    rock[cur] += dep; f.vol -= dep;
                    lava[cur] = 1f;
                    rockT[cur] = Basalt; ore[cur] = 0;
                    float buried = sed[cur] * 0.3f;
                    sed[cur] -= buried; rock[cur] += buried;
                    scar[cur] = Mathf.Max(scar[cur], 0.6f);
                    if (onDisturb != null) onDisturb(cur);

                    float gc = Ground(cur);
                    int best = -1, second = -1; float bg = gc, sg = gc;
                    for (int k = 0; k < 4; k++)
                    {
                        int n = G.Nbr[cur * 4 + k];
                        if (n < 0) continue;
                        float gn = Ground(n);
                        if (gn < bg) { second = best; sg = bg; bg = gn; best = n; }
                        else if (gn < sg) { second = n; sg = gn; }
                    }
                    if (best < 0 || f.vol < 0.03f || ++f.steps > 90) { rock[cur] += Mathf.Max(0f, f.vol); alive = false; break; }
                    f.cell = (second >= 0 && volRnd.NextDouble() < 0.2) ? second : best;
                    f.vol *= G.Area[cur] / G.Area[f.cell];
                    if (Ground(f.cell) < SeaLevel)
                    {
                        // la lave se fige au contact de l'eau et produit de la vapeur
                        float solidified = f.vol * 0.6f;
                        rock[f.cell] += solidified;
                        rockT[f.cell] = Basalt; ore[f.cell] = 0;
                        f.vol -= solidified;
                        if (rainK > 0f)
                        {
                            float steam = Mathf.Min(water[f.cell], Mathf.Min(Mathf.Max(0f, 1.2f - hum[f.cell]), 0.2f) * rainK);
                            water[f.cell] -= steam;
                            hum[f.cell] += steam / rainK;
                        }
                        lava[f.cell] = 0.6f;
                    }
                }
                if (alive) lavaFlows[i] = f; else lavaFlows.RemoveAt(i);
            }
        }
    }
}
