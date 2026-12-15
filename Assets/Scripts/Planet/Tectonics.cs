using System;
using UnityEngine;

namespace LivingPlanet
{
    // Plaques tectoniques : chaque plaque tourne autour d'un pôle d'Euler, transporte son relief,
    // crée des montagnes aux zones de convergence, des rifts/nouvelle croûte aux zones de divergence.
    public sealed partial class PlanetSim
    {
        public const int PlateCount = 14;
        public enum BoundaryKind { None, Divergence, Subduction, Collision, Transform }

        public bool tectonics = true;
        public float plateSpeed = 0.064f;   // échelle de dérive en cellules par année
        public float orogeny = 0.0004f;    // soulèvement par tick à la convergence maximale
        public float riftSink = 0.00008f;  // affaissement des rifts continentaux
        public float riftCrust = -14f;      // altitude de la nouvelle croûte océanique

        public byte[] plate;
        public float[] conv, rift;
        float[] convN, riftN, rockN, sedN, hardN;
        // Taux de décroissance par cellule pour la propagation conv[]/rift[] (largeur irrégulière des chaînes de
        // montagnes). Précalculé une seule fois (position fixe sur la grille) : évaluer un bruit de Perlin à
        // chaque itération de propagation (des millions de fois par pas tectonique) provoquait des freezes
        // perceptibles en vitesse rapide.
        // boundaryDecay (plus doux) sert à l'élargissement de conv[] seul (collines/contreforts qui portent
        // loin) ; riftDecay (plus marqué, portée resserrée d'origine) sert à rift[] pour que les failles et
        // fossés d'effondrement ne s'élargissent pas en même temps que les contreforts.
        float[] boundaryDecay;
        float[] riftDecay;
        // Marge de hauteur du soulèvement (voir StepGeology), précalculée pour la même raison : évaluée à chaque
        // cellule à CHAQUE pas (pas seulement tous les TectEvery pas), un bruit de Perlin recalculé en direct
        // y serait encore plus coûteux que pour boundaryDecay.
        public float[] orogenyHeightVariance;
        // Tampons transitoires du plissement (non sauvegardés, voir PlanetSave.FieldsLocked) : recalculés à chaque pas.
        float[] foldBandpass, foldBlurA, foldBlurB, crestShape;
        // Zone de plissement (convergence et coulissage, propagée), et sommet de chaîne voisin de chaque cellule.
        float[] foldSeed, foldZone, foldZoneN, foldPeak, foldPeakN;
        [NonSerialized] int[] foldAnchor, foldAnchorN;
        [NonSerialized] float[] foldOrigins, foldSpur;
        [NonSerialized] int[] foldValleyAnchor, foldValleyAnchorN;
        [NonSerialized] float[] foldValleyRatio;
        // Flambage de la croûte (Biot) : la plaque comprimée se plisse à une longueur d'onde dominante, avec des
        // plis perpendiculaires à la compression. Deux bandes (≈ 9 et ≈ 16 cellules), mélangées par un bruit stable,
        // donnent un espacement irrégulier des chaînons. Nombres de passes de moyenne 5 points pour chaque flou.
        static readonly int[] FoldPasses = { 3, 7, 10, 24 };
        const float FoldGrowth = 2f;        // taux de croissance des plis par an à compression maximale
        Vector3[] warp, seeds, axis;
        float[] rate, acc;
        bool[] activePlates = new bool[PlateCount];
        bool[] ready;
        Quaternion[] rotations;
        float cellAngle, speedNorm;
        int tectPhase;
        const int TectEvery = 8;

        static Vector3 RandomUnit(System.Random r)
        {
            while (true)
            {
                var v = new Vector3((float)r.NextDouble() * 2f - 1f, (float)r.NextDouble() * 2f - 1f, (float)r.NextDouble() * 2f - 1f);
                float m = v.sqrMagnitude;
                if (m > 0.05f && m <= 1f) return v / Mathf.Sqrt(m);
            }
        }

        static uint MixHash(uint x)
        {
            x ^= x >> 16;
            x *= 0x7feb352d;
            x ^= x >> 15;
            x *= 0x846ca68b;
            return x ^ (x >> 16);
        }

        // Hash spatial pur (statique, ne dérive pas dans le temps) donnant une valeur déterministe dans [0,1)
        // pour une cellule et un usage (`salt`) donnés — sert de base aux variantes "figées par lieu".
        // Tirage déterministe dans [0, 1[ propre à une cellule et à un pas de simulation. Entièrement en entiers :
        // un sinus en virgule flottante de `tick * constante` perd sa partie fractionnaire après quelques
        // centaines d'années simulées, et des cellules voisines finissent par partager le même tirage.
        static float TickHashUnit(int c, int tick, uint salt)
        {
            uint h = MixHash((uint)c * 374761393u ^ (uint)tick * 2246822519u ^ salt);
            return (h & 0x00ffffffu) / 16777216f;
        }

        static float CellHashUnit(int c, uint salt)
        {
            return MixHash((uint)c ^ salt) / (float)uint.MaxValue;
        }

        // Variance aléatoire déterministe (±10%) appliquée aux angles de pente/repos, pour éviter une inclinaison
        // strictement identique partout et obtenir des reliefs moins artificiels. `salt` différencie les usages.
        // Elle dérive lentement dans le temps (le sol/relief "vieillit") par paliers de SlopeDriftYears années,
        // interpolés en douceur pour éviter tout saut brusque d'inclinaison d'une cellule à l'autre instant.
        const float SlopeDriftYears = 150f;

        static float SlopeVariance(int c, uint salt, int yearNumber)
        {
            float t = yearNumber / SlopeDriftYears;
            int e0 = Mathf.FloorToInt(t);
            float frac = Mathf.SmoothStep(0f, 1f, t - e0);
            float v0 = SlopeHashUnit(c, salt, e0);
            float v1 = SlopeHashUnit(c, salt, e0 + 1);
            return 0.9f + Mathf.Lerp(v0, v1, frac) * 0.2f;
        }

        static float SlopeHashUnit(int c, uint salt, int epoch)
        {
            return CellHashUnit(c, salt ^ (uint)(epoch * 2654435761L));
        }

        static float EpochValue(int plateId, int epoch, int salt)
        {
            uint key = (uint)(plateId * 73856093 ^ epoch * 19349663 ^ salt * 83492791);
            return (MixHash(key) & 0x00ffffff) / 16777215f;
        }

        static Vector3 EpochAxis(int plateId, int epoch)
        {
            Vector3 axis = new Vector3(
                EpochValue(plateId, epoch, 11) * 2f - 1f,
                EpochValue(plateId, epoch, 23) * 2f - 1f,
                EpochValue(plateId, epoch, 37) * 2f - 1f);
            return axis.sqrMagnitude > 1e-5f ? axis.normalized : Vector3.up;
        }

        void InitPlates(System.Random rnd)
        {
            plate = new byte[M];
            conv = new float[M]; rift = new float[M]; convN = new float[M]; riftN = new float[M];
            rockN = new float[M]; sedN = new float[M]; hardN = new float[M];
            boundaryDecay = new float[M];
            riftDecay = new float[M];
            orogenyHeightVariance = new float[M];
            warp = new Vector3[M];
            seeds = new Vector3[PlateCount]; axis = new Vector3[PlateCount];
            rate = new float[PlateCount]; acc = new float[PlateCount];
            activePlates = new bool[PlateCount];
            ready = new bool[PlateCount]; rotations = new Quaternion[PlateCount];
            cellAngle = Mathf.PI * 0.5f / G.N;

            float maxRate = 0f;
            for (int p = 0; p < PlateCount; p++)
            {
                seeds[p] = RandomUnit(rnd);
                axis[p] = RandomUnit(rnd);
                activePlates[p] = true;
                rate[p] = cellAngle * (0.3f + 0.7f * (float)rnd.NextDouble()) * plateSpeed;
                acc[p] = 0f;
                if (rate[p] > maxRate) maxRate = rate[p];
            }
            speedNorm = 1f / (2f * maxRate + 1e-6f);

            Vector3 o1 = RandomUnit(rnd) * 37f, o2 = RandomUnit(rnd) * 41f, o3 = RandomUnit(rnd) * 29f;
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    Vector3 d = G.Dir[c];
                    warp[c] = d + 0.3f * new Vector3(
                        Noise.Perlin(d.x * 2.4f + o1.x, d.y * 2.4f + o1.y, d.z * 2.4f + o1.z),
                        Noise.Perlin(d.x * 2.4f + o2.x, d.y * 2.4f + o2.y, d.z * 2.4f + o2.z),
                        Noise.Perlin(d.x * 2.4f + o3.x, d.y * 2.4f + o3.y, d.z * 2.4f + o3.z));
                    boundaryDecay[c] = 0.93f + 0.035f * Noise.Perlin(d.x * 9f + 41.3f, d.y * 9f - 17.9f, d.z * 9f + 6.4f);
                    riftDecay[c] = 0.88f + 0.05f * Noise.Perlin(d.x * 9f + 41.3f, d.y * 9f - 17.9f, d.z * 9f + 6.4f);
                    // Deux échelles de bruit : grands massifs plus hauts ou plus bas, et pics/cols rapprochés
                    // le long d'une même chaîne.
                    orogenyHeightVariance[c] = Mathf.Clamp(1f + 0.35f * Noise.Perlin(
                        d.x * 13f + 71.2f, d.y * 13f - 29.4f, d.z * 13f + 18.6f) + 0.4f * Noise.Perlin(
                        d.x * 31f - 12.7f, d.y * 31f + 54.1f, d.z * 31f + 9.3f), 0.3f, 1.8f);
                }
            });
            AssignPlates();
            ComputeActivity();
            InitStress(rnd);
        }

        public void MigrateTectonicTimescale()
        {
            plateSpeed *= 0.02f;
            if (rate == null || acc == null) return;
            speedNorm *= 50f;
            for (int p = 0; p < PlateCount; p++)
            {
                rate[p] *= 0.02f;
                acc[p] *= 0.02f;
            }
        }

        public void MigratePlateDriftSpeed()
        {
            plateSpeed *= 2f;
            if (rate == null) return;
            speedNorm *= 0.5f;
            for (int p = 0; p < rate.Length; p++) rate[p] *= 2f;
        }

        public void MigrateVisiblePlateDrift()
        {
            for (int i = 0; i < 2; i++) MigratePlateDriftSpeed();
        }

        public void MigrateActivePlates()
        {
            activePlates = new bool[PlateCount];
            if (plate == null) return;
            for (int c = 0; c < plate.Length; c++) activePlates[plate[c]] = true;
        }

        void AssignPlates()
        {
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    Vector3 w = warp[c];
                    float best = float.MinValue; int bp = 0;
                    for (int p = 0; p < PlateCount; p++)
                    {
                        if (!activePlates[p]) continue;
                        float d = w.x * seeds[p].x + w.y * seeds[p].y + w.z * seeds[p].z;
                        if (d > best) { best = d; bp = p; }
                    }

                    plate[c] = (byte)bp;
                }
            });
        }

        // Normale locale de la frontière entre la plaque de c et la plaque q, orientée vers q. Estimée sur un voisinage
        // de 3 cellules (centre des cellules de q moins centre de celles de la plaque de c) : la direction vers un voisin
        // de grille isolé change en escalier le long d'une frontière oblique, ce qui faisait alterner coulissage et
        // divergence sur de très courtes distances.
        bool BoundaryNormal(int c, int q, out Vector3 dir)
        {
            dir = Vector3.zero;
            int pc = plate[c];
            Vector3 x = G.Dir[c];
            System.Span<int> seen = stackalloc int[32];
            seen[0] = c;
            int count = 1, head = 0, levelEnd = 1;
            for (int level = 0; level < 3; level++)
            {
                for (; head < levelEnd; head++)
                {
                    int a = seen[head];
                    for (int k = 0; k < 4; k++)
                    {
                        int n = G.Nbr[a * 4 + k];
                        if (n < 0) continue;
                        bool known = false;
                        for (int i = 0; i < count; i++) if (seen[i] == n) { known = true; break; }
                        if (!known && count < 32) seen[count++] = n;
                    }
                }
                levelEnd = count;
            }
            Vector3 other = Vector3.zero, same = Vector3.zero;
            int no = 0, ns = 0;
            for (int i = 1; i < count; i++)
            {
                int m = seen[i];
                if (plate[m] == pc) { same += G.Dir[m] - x; ns++; }
                else if (plate[m] == q) { other += G.Dir[m] - x; no++; }
            }
            if (no == 0) return false;
            Vector3 v = other / no - (ns > 0 ? same / ns : Vector3.zero);
            v -= x * Vector3.Dot(v, x);
            if (v.sqrMagnitude < 1e-14f) return false;
            dir = v.normalized;
            return true;
        }

        public BoundaryKind PlateBoundary(int c, int n, out float strength)
        {
            strength = 0f;
            if (plate == null || axis == null || rate == null || c < 0 || n < 0 || c >= M || n >= M || plate[c] == plate[n])
                return BoundaryKind.None;
            Vector3 position = G.Dir[c];
            Vector3 between = G.Dir[n] - position;
            if (between.sqrMagnitude < 1e-12f) return BoundaryKind.None;
            Vector3 normal;
            if (!BoundaryNormal(c, plate[n], out normal)) normal = between.normalized;
            Vector3 relative = Vector3.Cross(axis[plate[c]] * rate[plate[c]] - axis[plate[n]] * rate[plate[n]], position);
            float closing = Vector3.Dot(relative, normal) * speedNorm;
            Vector3 along = Vector3.Cross(position, normal).normalized;
            float shear = Vector3.Dot(relative, along) * speedNorm;
            strength = Mathf.Sqrt(closing * closing + shear * shear);
            if (strength < 1e-6f) return BoundaryKind.None;
            if (Mathf.Abs(shear) > Mathf.Abs(closing)) return BoundaryKind.Transform;
            if (closing < 0f) return BoundaryKind.Divergence;
            return Ground(c) >= SeaLevel && Ground(n) >= SeaLevel ? BoundaryKind.Collision : BoundaryKind.Subduction;
        }

        void BoundaryForces(int c, out float cv, out float rf, out float fs)
        {
            cv = rf = fs = 0f;
            int pc = plate[c];
            Vector3 x = G.Dir[c];
            for (int k = 0; k < 4; k++)
            {
                int n = G.Nbr[c * 4 + k];
                if (n < 0) continue;
                int q = plate[n];
                if (q == pc) continue;
                Vector3 vp = Vector3.Cross(axis[pc] * rate[pc], x);
                Vector3 vq = Vector3.Cross(axis[q] * rate[q], x);
                Vector3 dir;
                if (!BoundaryNormal(c, q, out dir)) dir = (G.Dir[n] - x).normalized;
                Vector3 relative = vp - vq;
                float cl = Vector3.Dot(relative, dir) * speedNorm;
                float shear = Vector3.Dot(relative, Vector3.Cross(x, dir).normalized) * speedNorm;
                if (-cl <= Mathf.Abs(shear)) fs = Mathf.Max(fs, Mathf.Sqrt(cl * cl + shear * shear));
                if (Mathf.Abs(shear) > Mathf.Abs(cl)) continue;
                if (cl > cv) cv = cl;
                if (-cl > rf) rf = -cl;
            }
        }

        void EnsureFoldSeed()
        {
            if (foldSeed != null && foldSeed.Length == M) return;
            foldSeed = new float[M];
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    BoundaryForces(c, out float cv, out float rf, out float fs);
                    foldSeed[c] = fs;
                }
            });
        }

        void ComputeActivity()
        {
            var nbr = G.Nbr;
            if (foldSeed == null || foldSeed.Length != M) foldSeed = new float[M];
            var fseed = foldSeed;
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    BoundaryForces(c, out float cv, out float rf, out float fs);
                    conv[c] = cv; rift[c] = rf; fseed[c] = fs;
                }
            });

            // Portée élargie et décroissance adoucie (vs. 0.8 avant) pour que conv[]/rift[] forment un vrai
            // dégradé de collines/contreforts sur une large bande autour des frontières de plaques, et pas
            // seulement sur 2-3 cellules juste à la limite (voir aussi le terme linéaire ajouté à l'orogenèse
            // dans PlanetSim.StepGeology, qui exploite cette queue de dégradé au lieu de l'écraser).
            // Un taux de décroissance identique partout, propagé cellule par cellule sur la grille, forme des
            // "dents" parfaitement régulières et régulièrement espacées le long de la frontière (chaque cellule
            // de bordure agit comme une source ponctuelle identique). Un bruit spatial stable fait varier ce
            // taux (largeur de la chaîne irrégulière d'un endroit à l'autre, crêtes qui se chevauchent).
            // La portée de rift[] reste resserrée (comme avant) : seule celle de conv[] est élargie pour les
            // collines/contreforts — sans cette séparation, élargir la propagation agrandissait aussi les
            // failles/fossés d'effondrement bien au-delà de leur largeur voulue.
            int itersRift = Mathf.Max(4, G.N / 14);
            int itersConv = Mathf.Max(10, G.N / 6);
            for (int it = 0; it < itersRift; it++)
            {
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float a = conv[c], b = rift[c];
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0) continue;
                            float decay = boundaryDecay[n];
                            float x = conv[n] * decay, y = rift[n] * riftDecay[n];
                            if (x > a) a = x;
                            if (y > b) b = y;
                        }
                        convN[c] = a; riftN[c] = b;
                    }
                });
                var t1 = conv; conv = convN; convN = t1;
                var t2 = rift; rift = riftN; riftN = t2;
            }
            // Passes supplémentaires : ne prolongent plus que conv[] (le dégradé de collines), rift[] n'évolue
            // plus au-delà de sa portée resserrée ci-dessus.
            for (int it = itersRift; it < itersConv; it++)
            {
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float a = conv[c];
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0) continue;
                            float x = conv[n] * boundaryDecay[n];
                            if (x > a) a = x;
                        }
                        convN[c] = a;
                    }
                });
                var t1 = conv; conv = convN; convN = t1;
            }
            // Passe de lissage (moyenne, pas maximum) : arrondit les dents issues de la propagation cellule par
            // cellule en une enveloppe continue, pour que les contreforts se fondent/chevauchent au lieu de
            // rester des pics espacés régulièrement d'une cellule de grille.
            for (int it = 0; it < 3; it++)
            {
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float a = conv[c], b = rift[c]; int cnt = 1;
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0) continue;
                            a += conv[n]; b += rift[n]; cnt++;
                        }
                        convN[c] = a / cnt; riftN[c] = b / cnt;
                    }
                });
                var t1 = conv; conv = convN; convN = t1;
                var t2 = rift; rift = riftN; riftN = t2;
            }
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++) { conv[c] = Mathf.Clamp01(conv[c]); rift[c] = Mathf.Clamp01(rift[c]); }
            });
        }

        // Zone de plissement : contrainte propagée dans la croûte et altitude de la frontière locale la plus proche.
        void ComputeFoldZone()
        {
            if (foldZone == null || foldZone.Length != M)
            {
                foldZone = new float[M]; foldZoneN = new float[M]; foldPeak = new float[M]; foldPeakN = new float[M];
            }
            if (foldAnchor == null || foldAnchor.Length != M)
            {
                foldAnchor = new int[M]; foldAnchorN = new int[M];
                foldOrigins = new float[M]; foldSpur = new float[M];
            }
            var nbr = G.Nbr;
            EnsureFoldSeed();
            Array.Copy(foldSeed, foldZone, M);
            int iterations = Mathf.Max(10, G.N / 6);
            for (int it = 0; it < iterations; it++)
            {
                var z = foldZone; var zn = foldZoneN;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float v = z[c];
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0 || plate[n] != plate[c]) continue;
                            float x = z[n] * boundaryDecay[n];
                            if (x > v) v = x;
                        }
                        zn[c] = v;
                    }
                });
                foldZone = zn; foldZoneN = z;
            }
            float highest = SeaLevel;
            for (int c = 0; c < M; c++)
            {
                bool boundary = foldSeed[c] > 0.04f;
                foldAnchor[c] = boundary ? c : -1;
                foldPeak[c] = boundary ? Ground(c) : float.NegativeInfinity;
                if (boundary)
                    for (int k = 0; k < 4; k++)
                    {
                        int n = nbr[c * 4 + k];
                        if (n >= 0 && plate[n] != plate[c]) foldPeak[c] = Mathf.Max(foldPeak[c], Ground(n));
                    }
                highest = Mathf.Max(highest, foldPeak[c]);
            }
            for (int c = 0; c < M; c++)
            {
                foldOrigins[c] = 0f;
                if (foldAnchor[c] < 0 || CellHashUnit(c, 0x7B36E1u) >= 0.55f) continue;
                float height = foldPeak[c], min = float.MaxValue, max = float.MinValue;
                int count = 0;
                for (int k = 0; k < 4; k++)
                {
                    int n = nbr[c * 4 + k];
                    if (n < 0 || plate[n] != plate[c] || foldAnchor[n] < 0) continue;
                    min = Mathf.Min(min, foldPeak[n]); max = Mathf.Max(max, foldPeak[n]); count++;
                }
                if (count >= 2 && (height > max + 0.05f || height < min - 0.05f)) foldOrigins[c] = 1f;
            }
            int spread = iterations + Mathf.Max(6, G.N / 10);
            for (int it = 0; it < spread; it++)
            {
                var z = foldZone; var pk = foldPeak; var pn = foldPeakN;
                var anchor = foldAnchor; var nextAnchor = foldAnchorN;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float v = pk[c];
                        int nearest = anchor[c];
                        float best = nearest >= 0 ? Vector3.Dot(G.Dir[c], G.Dir[nearest]) : -2f;
                        if (z[c] > 0.04f)
                            for (int k = 0; k < 4; k++)
                            {
                                int n = nbr[c * 4 + k];
                                if (n < 0 || plate[n] != plate[c] || anchor[n] < 0) continue;
                                float score = Vector3.Dot(G.Dir[c], G.Dir[anchor[n]]);
                                if (score > best) { best = score; nearest = anchor[n]; v = pk[n]; }
                            }
                        pn[c] = v; nextAnchor[c] = nearest;
                    }
                });
                foldPeak = pn; foldPeakN = pk;
                foldAnchor = nextAnchor; foldAnchorN = anchor;
            }

            // Une chaîne haute transmet le plissement plus loin dans la plaque ; sans relief élevé,
            // la portée reste celle calculée ci-dessus.
            int extension = Mathf.CeilToInt(iterations * Mathf.Clamp01((highest - SeaLevel - 35f) / 115f));
            for (int it = 0; it < extension; it++)
            {
                var z = foldZone; var zn = foldZoneN;
                var pk = foldPeak; var pn = foldPeakN;
                var anchor = foldAnchor; var nextAnchor = foldAnchorN;
                int distance = it;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float v = z[c], peak = pk[c];
                        int origin = anchor[c];
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0 || plate[n] != plate[c] || z[n] <= 0.04f) continue;
                            float height = Mathf.Clamp01((pk[n] - SeaLevel - 35f) / 115f);
                            if ((distance + 1f) > height * iterations) continue;
                            float candidate = z[n] * Mathf.Min(0.98f, boundaryDecay[n] + 0.025f * height);
                            if (candidate > v) { v = candidate; peak = pk[n]; origin = anchor[n]; }
                        }
                        zn[c] = v; pn[c] = peak; nextAnchor[c] = origin;
                    }
                });
                foldZone = zn; foldZoneN = z;
                foldPeak = pn; foldPeakN = pk;
                foldAnchor = nextAnchor; foldAnchorN = anchor;
            }
            for (int c = 0; c < M; c++)
            {
                int a = foldAnchor[c];
                foldSpur[c] = a >= 0 ? foldOrigins[a] : 0f;
            }
        }

        // Relief de plissement : bande passante (flou étroit - flou large) de l'altitude, calculée dans chaque plaque.
        // Les creux et les bosses de cette bande servent de perturbation que le flambage amplifie.
        void ComputeFoldBandpass()
        {
            if (foldBandpass == null || foldBandpass.Length != M)
            {
                foldBandpass = new float[M]; foldBlurA = new float[M]; foldBlurB = new float[M];
                crestShape = new float[M];
            }
            var nbr = G.Nbr;
            ComputeFoldZone();
            var a = foldBlurA; var b = foldBlurB;
            for (int c = 0; c < M; c++)
            {
                // Petite graine stable pour amorcer le flambage même sur un terrain plat.
                float g = Ground(c);
                a[c] = g + (CellHashUnit(c, 0x6F1D5A3u) - 0.5f) * 3f;
                foldBandpass[c] = 0f;
            }
            // Sur les grilles fines, la longueur d'onde grandit (en cellules) pour rester proportionnelle à la planète.
            float widen = Mathf.Clamp(G.N / 96f, 1f, 1.5f);
            widen *= widen;
            int stage = 0, passes = Mathf.RoundToInt(FoldPasses[3] * widen);
            for (int pass = 1; pass <= passes; pass++)
            {
                var src = a; var dst = b;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float sum = src[c]; int cnt = 1;
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0 || plate[n] != plate[c]) continue;
                            sum += src[n]; cnt++;
                        }
                        dst[c] = sum / cnt;
                    }
                });
                a = dst; b = src;
                if (stage < 4 && pass == Mathf.RoundToInt(FoldPasses[stage] * widen))
                {
                    // Étapes 0 et 2 : bande courte (poids 1-w), étapes 1 et 3 : bande longue (poids w) ;
                    // chaque bande = flou étroit - flou large.
                    float sign = stage < 2 ? 1f : -1f;
                    bool longBand = (stage & 1) == 1;
                    var result = foldBandpass; var blur = a;
                    Par.For(M, (s, e) =>
                    {
                        for (int c = s; c < e; c++)
                        {
                            float w = Mathf.Clamp01((orogenyHeightVariance[c] - 0.8f) / 0.4f);
                            result[c] += sign * (longBand ? w : 1f - w) * blur[c];
                        }
                    });
                    stage++;
                }
            }
            // Un déplacement lent du bruit fait évoluer pics et cols sans saut à une frontière d'époque.
            float phase = (float)((tick / (double)TicksPerYear / 120.0) % (2.0 * Math.PI));
            Vector3 crestDrift = new Vector3(0.4f * Mathf.Sin(phase), 0.4f * (Mathf.Cos(phase) - 1f),
                0.2f * Mathf.Sin(2f * phase));
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    Vector3 d = G.Dir[c] * 8f + crestDrift;
                    float broad = Noise.Perlin(d.x + 23.7f, d.y - 11.3f, d.z + 7.1f);
                    float detail = Noise.Perlin(d.x * 2f - 19.1f, d.y * 2f + 8.7f, d.z * 2f + 31.4f);
                    crestShape[c] = Mathf.Clamp01(0.5f + 2.4f * broad + 0.4f * detail);
                }
            });
        }

        static float FoldCeiling(float seaLevel, float summit, float proximity, float baseline)
        {
            float cap = 1.02f * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(proximity / 0.65f));
            float target = seaLevel + cap * summit;
            float mountainSupport = Mathf.Clamp01((summit - 40f) / 40f);
            return Mathf.Lerp(Mathf.Max(target, baseline + 4f), target, mountainSupport);
        }

        float FoldValleyRatio(int c)
        {
            int anchor = foldAnchor[c];
            if (anchor < 0) return 0.45f;
            float distance = Vector3.Angle(G.Dir[c], G.Dir[anchor]) * Mathf.Deg2Rad * G.Radius / G.CellSize;
            return Mathf.Lerp(0.75f, 0.45f, Mathf.Clamp01(distance / Mathf.Max(1f, G.N * 0.25f)));
        }

        // Un pli cesse d'attirer la matière quand la pente vers sa crête dépasse l'angle de repos :
        // sinon les éboulements ne suffisent plus à empêcher falaises et canyons entre les crêtes.
        static float FoldSlopeGate(float rise, float distance)
        {
            float steady = 1.0f * distance;
            return Mathf.Clamp01(2f - rise / steady);
        }

        void ComputeFoldValleyAnchors()
        {
            if (foldValleyAnchor == null || foldValleyAnchor.Length != M)
            {
                foldValleyAnchor = new int[M];
                foldValleyAnchorN = new int[M];
                foldValleyRatio = new float[M];
            }
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    bool crest = foldZone[c] > 0.04f && foldBandpass[c] > 0f && Ground(c) > SeaLevel;
                    if (crest)
                    {
                        Vector3 direction = Vector3.Cross(axis[plate[c]] * rate[plate[c]], G.Dir[c]).normalized;
                        for (int k = 0; k < 4; k++)
                        {
                            int edge = c * 4 + k, n = G.Nbr[edge];
                            if (n >= 0 && plate[n] == plate[c] &&
                                (direction.sqrMagnitude < 0.5f || Mathf.Abs(Vector3.Dot(G.Tan[edge], direction)) > 0.5f) &&
                                foldBandpass[n] > foldBandpass[c]) { crest = false; break; }
                        }
                    }
                    foldValleyAnchor[c] = crest ? c : -1;
                    foldValleyRatio[c] = foldZone[c] > 0.04f ? FoldValleyRatio(c) : 0.45f;
                }
            });
            int reach = Mathf.Max(6, G.N / 12);
            for (int i = 0; i < reach; i++)
            {
                var previous = foldValleyAnchor;
                var next = foldValleyAnchorN;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        int anchor = previous[c];
                        float best = anchor >= 0 ? Vector3.Dot(G.Dir[c], G.Dir[anchor]) : -2f;
                        for (int k = 0; k < 4; k++)
                        {
                            int n = G.Nbr[c * 4 + k];
                            if (n < 0 || plate[n] != plate[c] || previous[n] < 0) continue;
                            float score = Vector3.Dot(G.Dir[c], G.Dir[previous[n]]);
                            if (score > best) { best = score; anchor = previous[n]; }
                        }
                        next[c] = anchor;
                    }
                });
                foldValleyAnchor = next;
                foldValleyAnchorN = previous;
            }
        }

        void AdvectCrust(float dt)
        {
            var nbr = G.Nbr;
            // Trop peu de cellules par plaque sur les grilles minuscules (tests) pour y loger une longueur d'onde.
            float foldRate = G.N >= 64 ? FoldGrowth * DebugFactor(DebugControl.Folding) * Mathf.Min(plateSpeed, 0.032f * Activity) / 0.032f : 0f;
            // Le champ de plissement évolue lentement : le recalculer un pas tectonique sur quatre suffit.
            if (foldRate > 0f && (foldBandpass == null || (tick / TectEvery) % 4 == 0)) ComputeFoldBandpass();
            if (foldRate > 0f) ComputeFoldValleyAnchors();
            var fold = foldBandpass;
            var crest = crestShape;
            // Étend la contrainte dans chaque plaque, sans élargir les zones de magma ou de rift.
            Array.Copy(conv, convN, M);
            var shortening = convN;
            var shorteningNext = riftN;
            // Les deux premières cases de thOut mémorisent la source de contrainte pendant sa propagation.
            int anchorSlot = 0;
            for (int c = 0; c < M; c++) thOut[c * 4] = c;
            int reach = Mathf.Max(4, G.N / 32);
            for (int it = 0; it < reach; it++)
            {
                int sourceSlot = anchorSlot, destinationSlot = 1 - anchorSlot;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        float pressure = shortening[c];
                        float anchor = thOut[c * 4 + sourceSlot];
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[c * 4 + k];
                            if (n < 0 || plate[n] != plate[c] || rift[n] >= shortening[n]) continue;
                            float candidate = shortening[n] * 0.84f;
                            if (candidate > pressure)
                            {
                                pressure = candidate;
                                anchor = thOut[n * 4 + sourceSlot];
                            }
                        }
                        shorteningNext[c] = pressure;
                        thOut[c * 4 + destinationSlot] = anchor;
                    }
                });
                var previous = shortening; shortening = shorteningNext; shorteningNext = previous;
                anchorSlot = destinationSlot;
            }
            float radiusSquared = G.Radius * G.Radius;
            float noiseScale = G.N * 0.15f;
            float cliffRelaxation = 0.2f * (1f - Mathf.Exp(-20f * dt));
            float foldFill = 0.25f * (1f - Mathf.Exp(-10f * dt));
            // La dérive accélérée ne doit pas produire une compression instantanée illimitée.
            float compressionSpeed = Mathf.Min(plateSpeed, 0.032f * Activity);
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    if (shortening[c] <= 0.02f || shortening[c] <= rift[c]) { rockN[c] = 0f; continue; }
                    Vector3 anchorDir = G.Dir[(int)thOut[c * 4 + anchorSlot]];
                    float noise = Noise.Perlin(anchorDir.x * noiseScale + 23.7f,
                        anchorDir.y * noiseScale - 11.3f, anchorDir.z * noiseScale + 7.1f);
                    rockN[c] = Mathf.Clamp01(0.5f + noise * 1.1f);
                }
            });
            // Le tampon de propagation est libre. Les deux côtés d'une arête doivent utiliser
            // la même épaisseur de roche exportable, même si le fond atteint sa limite.
            var exportableRock = shorteningNext;
            int slopeYear = YearNumber;
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    int b = c * 4, p = plate[c];
                    float ground = Ground(c);
                    float mobile = Mathf.Max(0f, rock[c] - magmaInflation[c] - MobileCrustBase) + sed[c];
                    float total = 0f;
                    Vector3 pressureGradient = Vector3.zero;
                    if (shortening[c] > 0.02f)
                    {
                        for (int k = 0; k < 4; k++)
                        {
                            int n = nbr[b + k];
                            if (n >= 0 && plate[n] == p)
                                pressureGradient += G.Tan[b + k] * (shortening[n] - shortening[c]);
                        }
                        if (pressureGradient.sqrMagnitude > 1e-10f) pressureGradient.Normalize();
                    }
                    float foldGate = 0f;
                    Vector3 foldAxis = Vector3.zero;
                    if (foldRate > 0f && foldZone[c] > 0.04f && foldZone[c] > rift[c])
                    {
                        // Compression selon la dérive ; repli sur le gradient si la plaque est à l'arrêt.
                        foldAxis = Vector3.Cross(axis[p] * rate[p], G.Dir[c]);
                        if (foldAxis.sqrMagnitude < 1e-12f)
                            for (int k = 0; k < 4; k++)
                            {
                                int n = nbr[b + k];
                                if (n >= 0 && plate[n] == p) foldAxis += G.Tan[b + k] * (foldZone[n] - foldZone[c]);
                            }
                        if (foldAxis.sqrMagnitude > 1e-12f)
                        {
                            foldGate = Mathf.Clamp01((foldZone[c] - 0.04f) / 0.25f);
                            // Direction de dérive déviée de façon stable de +/-15 % de demi-tour (+/-27°).
                            float skew = (orogenyHeightVariance[c] - 1f) / 0.2f * 0.15f * Mathf.PI;
                            skew = Mathf.Clamp(skew, -0.15f * Mathf.PI, 0.15f * Mathf.PI);
                            foldAxis = Quaternion.AngleAxis(skew * Mathf.Rad2Deg, G.Dir[c]) * foldAxis.normalized;
                        }
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        int n = nbr[b + k];
                        float foldFluxTotal = 0f, foldFluxLimit = float.MaxValue;
                        Vector3 angularVelocity = axis[p] * rate[p];
                        if (n >= 0 && plate[n] != p)
                            angularVelocity = (angularVelocity + axis[plate[n]] * rate[plate[n]]) * 0.5f;
                        float fraction = n >= 0
                            ? Mathf.Max(0f, Vector3.Dot(angularVelocity, G.EdgeFlux[b + k]) *
                                dt * radiusSquared / G.Area[c])
                            : 0f;
                        if (n >= 0)
                        {
                            if (plate[n] == p && shortening[n] > shortening[c] && shortening[n] > rift[n])
                            {
                                float compression = shortening[n] - shortening[c];
                                float riftFactor = 1f - Mathf.Clamp01(Mathf.Max(rift[c], rift[n]) / shortening[n]);
                                float crestFactor = foldRate > 0f ? Mathf.Lerp(0.15f, 1.85f, crest[n]) : 1f;
                                fraction += 1.35f * compressionSpeed * dt * compression * riftFactor * crestFactor;
                            }
                            if (plate[n] == p && shortening[c] > rift[c] && shortening[n] > rift[n] &&
                                rockN[n] > rockN[c] && pressureGradient.sqrMagnitude > 0.5f)
                            {
                                float across = 1f - Mathf.Abs(Vector3.Dot(G.Tan[b + k], pressureGradient));
                                float pressure = Mathf.Min(shortening[c], shortening[n]);
                                fraction += 0.04f * compressionSpeed * dt * pressure * (rockN[n] - rockN[c]) * across;
                            }
                            if (foldRate > 0f && plate[n] == p && mobile > 1e-8f && shortening[c] > 0.08f &&
                                shortening[c] > rift[c] && compressionSpeed > 0f)
                            {
                                // Les segments bas de la crête s'abaissent vers leurs flancs, sans détruire la matière.
                                float target = SeaLevel + MaxHeight * Mathf.Lerp(0.2f, 0.9f, crest[c]);
                                float excess = Mathf.Max(0f, ground - target);
                                float drop = Mathf.Max(0f, ground - Ground(n));
                                float pressure = Mathf.Clamp01((shortening[c] - 0.08f) / 0.25f);
                                fraction += 1.5f * (compressionSpeed / 0.032f) * dt * pressure *
                                    Mathf.Min(excess, 0.5f * drop) / mobile;
                            }
                            if (foldGate > 0f && plate[n] == p && mobile > 1e-8f && fold[n] > fold[c])
                            {
                                // La matière migre des creux vers les bosses de la bande passante, le long de
                                // l'axe de compression : les bosses grandissent en crêtes parallèles à la frontière
                                // et les creux deviennent des vallées. La croissance sature avec l'amplitude.
                                float along = Vector3.Dot(G.Tan[b + k], foldAxis);
                                // Le plafond vise 102 % du relief local près de la chaîne.
                                float summit = Mathf.Max(foldPeak[n], SeaLevel) - SeaLevel;
                                float proximity = Mathf.Clamp01(foldZone[n] / 0.6f);
                                float neighborLevel = Ground(n);
                                float baseline = neighborLevel - fold[n];
                                // Une chaîne émergée peut soutenir des plis plus hauts que les petites ondulations du fond.
                                float mountainSupport = Mathf.Clamp01((summit - 40f) / 40f);
                                float ceiling = FoldCeiling(SeaLevel, summit, proximity, baseline);
                                float baseLimit = (ground < SeaLevel ? 22f : 12f) +
                                    0.3f * Mathf.Max(0f, ground - SeaLevel);
                                float limit = Mathf.Lerp(baseLimit, Mathf.Max(baseLimit, ceiling - baseline), mountainSupport);
                                float headroom = Mathf.Clamp01((ceiling - neighborLevel) / 12f);
                                float lift = 0.4f + 1.6f * Mathf.Clamp01((SeaLevel + summit - neighborLevel) / 120f);
                                lift *= 1f + mountainSupport * (2f * Mathf.Clamp01((ceiling - neighborLevel) / 60f) +
                                    4f * (1f - headroom));
                                float room = headroom * lift * Mathf.Clamp01(1f - fold[n] / limit) *
                                    Mathf.Clamp01(1f + fold[c] / limit);
                                float foldFlux = foldRate * foldGate * dt * along * along * (fold[n] - fold[c]) * room *
                                    Mathf.Lerp(1f, 3f, mountainSupport * proximity) * FoldSlopeGate(neighborLevel - ground, G.Dist[b + k]);
                                // Quatre voisins au plus alimentent le pli : limiter chacun évite de dépasser
                                // brutalement la hauteur cible lorsque le pas de temps augmente.
                                float maxFlux = Mathf.Min(0.25f, Mathf.Lerp(0.25f * dt, foldFill, mountainSupport)) *
                                    Mathf.Max(0f, ceiling - neighborLevel) * G.Area[n] / G.Area[c];
                                foldFluxTotal += foldFlux;
                                foldFluxLimit = Mathf.Min(foldFluxLimit, maxFlux);
                            }
                            if (foldGate > 0f && plate[n] == p && mobile > 1e-8f && ground > Ground(n))
                            {
                                float neighborLevel = Ground(n);
                                int valleyAnchor = foldValleyAnchor[n];
                                if (valleyAnchor >= 0)
                                {
                                    float summit = Mathf.Max(0f, Ground(valleyAnchor) - SeaLevel);
                                    float floor = SeaLevel + summit * foldValleyRatio[n];
                                    float deficit = Mathf.Max(0f, floor - neighborLevel);
                                    float available = Mathf.Max(0f, ground - floor);
                                    // Les fonds sous-marins peuvent transmettre la matière même
                                    // lorsque leurs voisines sont encore sous le plancher cible.
                                    if (ground < SeaLevel && neighborLevel < SeaLevel)
                                        available += ground - neighborLevel;
                                    // Près de la chaîne, le creux se comble plus vite pour rester proche de 75 %.
                                    float nearChain = Mathf.Clamp01((foldValleyRatio[n] - 0.45f) / 0.3f);
                                    fraction += DebugFactor(DebugControl.Folding) * Mathf.Min(0.25f * available,
                                        (0.47f + 1.5f * nearChain) * foldFill * deficit * G.Area[n] / G.Area[c]) / mobile;
                                }
                            }
                            if (foldGate > 0f && plate[n] == p && mobile > 1e-8f && foldSpur[n] > foldSpur[c] && foldAnchor[n] >= 0)
                            {
                                float along = Vector3.Dot(G.Tan[b + k], foldAxis);
                                int origin = foldAnchor[n];
                                float distance = Vector3.Angle(G.Dir[n], G.Dir[origin]) * Mathf.Deg2Rad * G.Radius / G.CellSize;
                                float summit = Mathf.Max(0f, foldPeak[n] - SeaLevel);
                                float target = SeaLevel + summit * 0.98f * Mathf.Exp(-Mathf.Max(0f, distance - 1f) / Mathf.Max(2f, G.N * 0.1f));
                                float room = Mathf.Max(0f, target - Ground(n));
                                float spurFlux = foldRate * foldGate * dt * (1f - along * along) *
                                    (foldSpur[n] - foldSpur[c]) * Mathf.Clamp01(room / 12f) *
                                    FoldSlopeGate(Ground(n) - ground, G.Dist[b + k]);
                                foldFluxTotal += spurFlux;
                                foldFluxLimit = Mathf.Min(foldFluxLimit, foldFill * room * G.Area[n] / G.Area[c]);
                            }
                            if (mobile > 1e-8f) fraction += Mathf.Min(foldFluxTotal, foldFluxLimit) / mobile;
                            if (mobile > 1e-8f)
                            {
                                // Étale aussi les anciens reliefs, même après le déplacement de la faille.
                                float neighborGround = Ground(n);
                                float inland = Mathf.SmoothStep(0f, 1f,
                                    Mathf.Clamp01((Mathf.Min(ground, neighborGround) - SeaLevel - 2f) / 8f));
                                float repose = Mathf.Lerp(1f, Mathf.Lerp(0.45f, 0.7f, hard[c]), inland) * SlopeVariance(c, 0x51A9D3u, slopeYear);
                                bool collision = plate[n] != p && ground > SeaLevel + 2f && neighborGround > SeaLevel + 2f &&
                                    Mathf.Min(shortening[c], shortening[n]) > 0.08f &&
                                    rift[c] < shortening[c] && rift[n] < shortening[n];
                                if (collision) repose *= 0.45f;
                                float excess = ground - neighborGround - repose * G.Dist[b + k];
                                if (excess > 0f)
                                {
                                    float cliff = Mathf.Max(0f, excess - 0.5f * G.Dist[b + k]);
                                    fraction += (0.5f * dt * excess + cliffRelaxation * cliff * (collision ? 1.5f : 1f)) / mobile;
                                }
                            }
                        }
                        thOut[b + k] = fraction;
                        total += fraction;
                    }
                    exportableRock[c] = LimitCrustOutflow(c, total);
                }
            });

            TransportCrust(exportableRock, true);

            // Un second passage stabilise les fortes falaises sans déplacer la matière hors du bilan.
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    int b = c * 4;
                    float ground = Ground(c);
                    float mobile = Mathf.Max(0f, rock[c] - magmaInflation[c] - MobileCrustBase) + sed[c];
                    float total = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        int n = nbr[b + k];
                        float fraction = 0f;
                        if (n >= 0 && mobile > 1e-8f)
                        {
                            float neighborGround = Ground(n);
                            float inland = Mathf.SmoothStep(0f, 1f,
                                Mathf.Clamp01((Mathf.Min(ground, neighborGround) - SeaLevel - 2f) / 8f));
                            float repose = Mathf.Lerp(1f, Mathf.Lerp(0.45f, 0.7f, hard[c]), inland) * SlopeVariance(c, 0x51A9D3u, slopeYear);
                            bool collision = plate[n] != plate[c] && ground > SeaLevel + 2f && neighborGround > SeaLevel + 2f &&
                                Mathf.Min(shortening[c], shortening[n]) > 0.08f &&
                                rift[c] < shortening[c] && rift[n] < shortening[n];
                            if (collision) repose *= 0.45f;
                            float excess = ground - neighborGround - repose * G.Dist[b + k];
                            fraction = 0.6f * cliffRelaxation * (collision ? 1.5f : 1f) * Mathf.Max(0f, excess) / mobile;
                        }
                        thOut[b + k] = fraction;
                        total += fraction;
                    }
                    exportableRock[c] = LimitCrustOutflow(c, total);
                }
            });
            TransportCrust(exportableRock, false);
            if (foldRate > 0f) UpliftFoldValleys(dt, foldFill);
        }

        // Le manteau soulève les creux entre la chaîne et ses plis vers leur plancher cible : la roche vient du
        // réservoir du manteau (équilibré ensuite par BalanceMantle), sans rien retirer aux crêtes.
        void UpliftFoldValleys(float dt, float foldFill)
        {
            float rate = DebugFactor(DebugControl.Folding) * 0.5f * foldFill;
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    int anchor = foldValleyAnchor[c];
                    if (anchor < 0 || foldZone[c] <= 0.04f || foldZone[c] <= rift[c] || foldBandpass[c] >= 0f) continue;
                    float summit = Mathf.Max(0f, Ground(anchor) - SeaLevel);
                    // La crête de référence ne dépasse pas la chaîne : le plancher ne peut pas s'emballer.
                    if (foldPeak[c] > SeaLevel) summit = Mathf.Min(summit, 1.02f * (foldPeak[c] - SeaLevel));
                    float deficit = SeaLevel + summit * foldValleyRatio[c] - Ground(c);
                    if (deficit <= 0f) continue;
                    float gate = Mathf.Clamp01((foldZone[c] - 0.04f) / 0.25f);
                    float lift = Mathf.Min(rate * gate * deficit, mantleSolid[c]);
                    if (lift <= 0f) continue;
                    rock[c] += lift;
                    mantleSolid[c] -= lift;
                }
            });
        }

        // Altitude de référence des planchers tectoniques (base de la croûte mobile, fond des rifts). Fixe, et
        // surtout pas le niveau de la mer courant : une fosse qui se creuse attire l'eau, fait baisser la mer,
        // et un plancher accroché à la mer descendrait avec elle, sans limite.
        public const float CrustDatum = 0f;
        // Temps caractéristique de brassage du manteau solide entre cellules (années simulées).
        const float MantleMixingYears = 1f;
        // Temps de retour du volume du manteau vers sa valeur d'origine (années simulées).
        const float MantleBalanceYears = 2f;
        // Profondeur maximale d'une fosse de subduction sous la référence, la même que pour les rifts.
        const float MaxTrenchDepth = 110f;
        // Épaisseur de référence calibrée sur le relief côtier et la dérive du relief en 40 ans.
        // Elle règle le débit des plaques. MaxTrenchDepth limite le prélèvement réel.
        const float MobileCrustBase = CrustDatum - 160f;

        double MantleVolume()
        {
            double total = 0d;
            for (int c = 0; c < M; c++) total += mantleSolid[c] * (double)G.Area[c];
            return total;
        }

        // Ferme le cycle de la roche par le manteau, dont le volume doit rester celui de la génération.
        // - Manteau en déficit (les dorsales et les volcans ont fabriqué de la croûte) : le fond océanique
        //   replonge là où il converge (subduction).
        // - Manteau en excès (des racines de montagnes s'y sont affaissées) : il ressort en croûte océanique
        //   neuve, surtout le long des dorsales.
        // La croûte totale reste ainsi constante : ce que les continents gagnent en hauteur, les océans ne le
        // perdent plus en profondeur, et le niveau de la mer cesse de dériver.
        void BalanceMantle(float dt)
        {
            // Le magma est du manteau fondu (voir InitMagma et StepMagma) : il compte dans le même réservoir.
            double surplus = 0d;
            for (int c = 0; c < M; c++)
                surplus += (mantleSolid[c] + magma[c] * MagmaSolidScale - InitialMantleSolid) * (double)G.Area[c];
            double share = 1d - Math.Exp(-dt / MantleBalanceYears);
            if (surplus < 0d) SubductOceanFloor(-surplus * share);
            else ExtrudeOceanFloor(surplus * share);
        }

        void ExtrudeOceanFloor(double volume)
        {
            if (volume <= 0d) return;
            double weightTotal = 0d;
            for (int c = 0; c < M; c++) weightTotal += ExtrusionWeight(c) * (double)G.Area[c];
            if (weightTotal <= 0d) return;
            float perWeight = (float)(volume / weightTotal);
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    float weight = ExtrusionWeight(c);
                    if (weight <= 0f) continue;
                    float extruded = Mathf.Min(Mathf.Min(weight * perWeight, riftCrust - Ground(c)), mantleSolid[c]);
                    if (extruded <= 0f) continue;
                    rock[c] += extruded;
                    mantleSolid[c] -= extruded;
                }
            });
        }

        // Fond océanique sous le niveau de la croûte neuve : l'essentiel sort aux dorsales, un peu partout ailleurs.
        float ExtrusionWeight(int c)
        {
            float depth = riftCrust - Ground(c);
            return depth <= 0f ? 0f : (rift[c] + 0.02f) * Mathf.Clamp01(depth / 20f);
        }

        // Le prélèvement est proportionnel à la convergence et s'annule en approchant de la profondeur maximale
        // d'une fosse, qui ne peut donc pas se creuser sans fin.
        void SubductOceanFloor(double volume)
        {
            double createdVolume = volume;
            if (createdVolume <= 0d) return;
            float trenchFloor = CrustDatum - MaxTrenchDepth;
            double weightTotal = 0d;
            for (int c = 0; c < M; c++) weightTotal += SubductionWeight(c, trenchFloor) * (double)G.Area[c];
            if (weightTotal <= 0d) return;
            float perWeight = (float)(createdVolume / weightTotal);
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    float weight = SubductionWeight(c, trenchFloor);
                    if (weight <= 0f) continue;
                    float subducted = Mathf.Min(weight * perWeight, Ground(c) - trenchFloor);
                    rock[c] -= subducted;
                    mantleSolid[c] += subducted;
                }
            });
        }

        // Fond océanique (plus bas que la croûte océanique neuve) en zone de convergence.
        float SubductionWeight(int c, float trenchFloor)
        {
            float ground = Ground(c);
            if (conv[c] <= 0.05f || ground >= riftCrust) return 0f;
            return conv[c] * Mathf.Clamp01((ground - trenchFloor) / 20f);
        }

        // Convection du manteau : le réservoir de chaque cellule revient vers la moyenne planétaire. Sans cela,
        // les dorsales épuisent le manteau sous elles pendant qu'il s'accumule sous les chaînes de montagnes.
        // La moyenne est pondérée par l'aire, donc le volume total est conservé.
        void CirculateMantle(float dt)
        {
            double total = 0d, area = 0d;
            for (int c = 0; c < M; c++)
            {
                total += mantleSolid[c] * (double)G.Area[c];
                area += G.Area[c];
            }
            float mean = (float)(total / area);
            float blend = 1f - Mathf.Exp(-dt / MantleMixingYears);
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++) mantleSolid[c] += (mean - mantleSolid[c]) * blend;
            });
        }

        // Les sédiments restent libres de circuler. Pour la roche seule, on ne peut pas
        // exporter davantage que ce qui reste au-dessus du fond maximal de subduction.
        float LimitCrustOutflow(int c, float total)
        {
            if (total > 0.9f)
            {
                float scale = 0.9f / total;
                for (int k = 0; k < 4; k++) thOut[c * 4 + k] *= scale;
                total = 0.9f;
            }
            float level = rock[c] - magmaInflation[c];
            float crust = Mathf.Max(0f, level - MobileCrustBase);
            float available = Mathf.Max(0f, level - (CrustDatum - MaxTrenchDepth));
            return crust * total > available ? available / total : crust;
        }

        // `spreading` : passage d'advection des plaques. Aux frontières divergentes, les deux plaques emportent
        // la croûte chacune de leur côté ; ce qui part est alors remplacé par de la roche montée du manteau
        // (expansion des fonds océaniques), sans dépasser l'altitude de la croûte océanique neuve. Sans ce
        // remplacement, chaque dorsale devenait une fosse sans fond qui vidait les océans.
        void TransportCrust(float[] exportableRock, bool spreading)
        {
            var nbr = G.Nbr; var back = G.Back;
            Par.For(M, (s, e) =>
            {
                for (int c = s; c < e; c++)
                {
                    int b = c * 4;
                    float outgoing = thOut[b] + thOut[b + 1] + thOut[b + 2] + thOut[b + 3];
                    float crust = exportableRock[c];
                    float retained = Mathf.Max(0f, rock[c] - magmaInflation[c] - MobileCrustBase) - crust;
                    float remainingRock = retained + crust * (1f - outgoing);
                    float remainingSed = sed[c] * (1f - outgoing);
                    float rockIn = 0f, sediment = remainingSed;
                    float hardness = remainingRock * hard[c], rockWeight = remainingRock;
                    float m0 = remainingSed * mix[b], m1 = remainingSed * mix[b + 1];
                    float m2 = remainingSed * mix[b + 2], m3 = remainingSed * mix[b + 3];
                    for (int k = 0; k < 4; k++)
                    {
                        int n = nbr[b + k];
                        if (n < 0) continue;
                        float fraction = thOut[n * 4 + back[b + k]] * G.Area[n] / G.Area[c];
                        if (fraction <= 0f) continue;
                        float incomingRock = exportableRock[n] * fraction;
                        float incomingSed = sed[n] * fraction;
                        rockIn += incomingRock;
                        rockWeight += incomingRock;
                        hardness += incomingRock * hard[n];
                        sediment += incomingSed;
                        int nb = n * 4;
                        m0 += incomingSed * mix[nb]; m1 += incomingSed * mix[nb + 1];
                        m2 += incomingSed * mix[nb + 2]; m3 += incomingSed * mix[nb + 3];
                    }
                    rockN[c] = rock[c] - crust * outgoing + rockIn;
                    sedN[c] = sediment;
                    if (spreading && rift[c] > 0.05f)
                    {
                        float lost = crust * outgoing - rockIn;
                        float room = riftCrust - (rockN[c] + sediment);
                        float created = Mathf.Min(Mathf.Min(lost, room), mantleSolid[c]);
                        if (created > 0f) { rockN[c] += created; mantleSolid[c] -= created; }
                    }
                    hardN[c] = rockWeight > 1e-8f ? hardness / rockWeight : hard[c];
                    if (sediment > 1e-8f)
                    {
                        mixN[b] = m0 / sediment; mixN[b + 1] = m1 / sediment;
                        mixN[b + 2] = m2 / sediment; mixN[b + 3] = m3 / sediment;
                    }
                    else
                    {
                        mixN[b] = mix[b]; mixN[b + 1] = mix[b + 1];
                        mixN[b + 2] = mix[b + 2]; mixN[b + 3] = mix[b + 3];
                    }
                }
            });
            var r = rock; rock = rockN; rockN = r;
            var s1 = sed; sed = sedN; sedN = s1;
            var h = hard; hard = hardN; hardN = h;
            var m = mix; mix = mixN; mixN = m;
        }

        // La fréquence dépend du temps simulé, pas de la vitesse demandée.
        public void StepTectonics(float timeScale = 1f)
        {
            int interval = TectEvery;
            if (++tectPhase < interval) return;
            tectPhase = 0;
            if (!tectonics || plate == null)
            {
                StepMagma(1f);
                return;
            }
            // Après chargement, reconstruire la contrainte avant de faire évoluer les axes des plaques.
            if (G.N >= 64) EnsureFoldSeed();
            float dt = interval / (float)TicksPerYear;
            int motionEpoch = YearNumber / 800;
            float driftBlend = 1f - Mathf.Exp(-dt / 400f);
            for (int p = 0; p < PlateCount; p++)
            {
                if (!activePlates[p]) continue;
                axis[p] = Vector3.Slerp(axis[p], EpochAxis(p, motionEpoch), driftBlend).normalized;
                float targetRate = cellAngle * (0.3f + 0.7f * EpochValue(p, motionEpoch, 53)) * plateSpeed;
                rate[p] = Mathf.Lerp(rate[p], targetRate, driftBlend);
            }

            Array.Clear(ready, 0, ready.Length);
            bool any = false;
            for (int p = 0; p < PlateCount; p++)
            {
                if (!activePlates[p]) continue;
                acc[p] += rate[p] * dt;
                if (acc[p] >= cellAngle)
                {
                    ready[p] = true;
                    rotations[p] = Quaternion.AngleAxis(-acc[p] * Mathf.Rad2Deg, axis[p]);
                    acc[p] = 0f;
                    any = true;
                }
            }

            AdvectCrust(dt);
            BalanceMantle(dt);
            CirculateMantle(dt);
            if (any)
            {
                // Au-delà des étiquettes (type de roche, minerai), toute la colonne géologique doit voyager
                // bodily avec sa plaque lors d'un pas de rotation complet : sans ça, un relief construit près
                // d'une frontière convergente (montagnes) restait figé à l'ancien emplacement de la faille au
                // lieu de suivre le flanc de la plaque qui s'en éloigne.
                int layers = SubductionLayerCount;
                Par.For(M, (s, e) =>
                {
                    for (int c = s; c < e; c++)
                    {
                        int p = plate[c];
                        int sc = ready[p] ? G.CellFromDir(rotations[p] * G.Dir[c]) : c;
                        if (ready[p] && plate[sc] != p)
                        {
                            // Juste à la frontière, l'échantillon inverse peut tomber d'un cran de l'autre côté
                            // (la frontière elle-même a aussi légèrement bougé) : au lieu d'abandonner et de
                            // garder c (ce qui figeait précisément le relief construit près des failles), on
                            // cherche la cellule de la même plaque la plus proche parmi les voisines directes.
                            int fallback = -1;
                            for (int k = 0; k < 4; k++)
                            {
                                int nb = G.Nbr[sc * 4 + k];
                                if (nb >= 0 && plate[nb] == p) { fallback = nb; break; }
                            }
                            sc = fallback >= 0 ? fallback : sc;
                        }
                        rockTN[c] = rockT[sc]; oreN[c] = ore[sc];
                        // Roche, sédiment et composition restent sur place : AdvectCrust les a déjà transportés
                        // à la vitesse de la plaque, en conservant le volume. Les recopier ici en plus déplaçait
                        // le relief près de trois fois plus vite que la plaque et perdait de la matière à chaque
                        // saut (69 % du sédiment en 170 ans dans VisibleDriftOver170Years).
                        rockN[c] = rock[c]; sedN[c] = sed[c]; hardN[c] = hard[sc];
                        magmaN[c] = magma[sc];
                        mantleSolidN[c] = mantleSolid[sc]; mantleResidualN[c] = mantleResidual[sc];
                        int b = c * 4, sb = sc * 4;
                        mixN[b] = mix[b]; mixN[b + 1] = mix[b + 1]; mixN[b + 2] = mix[b + 2]; mixN[b + 3] = mix[b + 3];
                        int lc = c * layers, lsc = sc * layers;
                        for (int k = 0; k < layers; k++) subductionLayersN[lc + k] = subductionLayers[lsc + k];
                    }
                });
                var rt = rockT; rockT = rockTN; rockTN = rt;
                var oo = ore; ore = oreN; oreN = oo;
                var r = rock; rock = rockN; rockN = r;
                var s1 = sed; sed = sedN; sedN = s1;
                var h = hard; hard = hardN; hardN = h;
                var m = mix; mix = mixN; mixN = m;
                var mg = magma; magma = magmaN; magmaN = mg;
                var ms = mantleSolid; mantleSolid = mantleSolidN; mantleSolidN = ms;
                var mr = mantleResidual; mantleResidual = mantleResidualN; mantleResidualN = mr;
                var sl = subductionLayers; subductionLayers = subductionLayersN; subductionLayersN = sl;
            }

            for (int p = 0; p < PlateCount; p++)
                if (activePlates[p])
                    seeds[p] = Quaternion.AngleAxis(rate[p] * dt * Mathf.Rad2Deg, axis[p]) * seeds[p];
            int plateEpoch = tick / (TicksPerYear * 250);
            if (plateEpoch > 0 && (tick - interval) / (TicksPerYear * 250) < plateEpoch)
                EvolvePlateBoundaries(plateEpoch);
            AssignPlates();
            ComputeActivity();
            StepMagma(interval / (float)TectEvery);
            AccumulateStress(interval);
        }

        void EvolvePlateBoundaries(int epoch)
        {
            var sizes = new int[PlateCount];
            for (int c = 0; c < M; c++) sizes[plate[c]]++;

            int free = -1, activeCount = 0;
            for (int p = 0; p < PlateCount; p++)
            {
                if (sizes[p] == 0) { activePlates[p] = false; if (free < 0) free = p; }
                else activeCount++;
            }

            int splitCell = -1;
            float splitScore = 0f;
            if (free >= 0)
            {
                for (int c = 0; c < M; c++)
                {
                    int p = plate[c];
                    float distance = Vector3.Angle(seeds[p], G.Dir[c]) * Mathf.Deg2Rad;
                    if (sizes[p] < M / PlateCount || distance < 2f * cellAngle) continue;
                    float score = rift[c] * distance;
                    if (rift[c] > 0.08f && score > splitScore) { splitScore = score; splitCell = c; }
                }
            }
            if (splitCell >= 0)
            {
                int parent = plate[splitCell];
                Vector3 position = G.Dir[splitCell];
                Vector3 tangent = Vector3.ProjectOnPlane(position - seeds[parent], position);
                if (tangent.sqrMagnitude < 1e-5f) tangent = Vector3.Cross(position, axis[parent]);
                if (tangent.sqrMagnitude < 1e-5f)
                    tangent = Vector3.Cross(position, Mathf.Abs(position.y) < 0.9f ? Vector3.up : Vector3.right);
                tangent.Normalize();
                seeds[free] = position;
                Vector3 omega = axis[parent] * rate[parent] + Vector3.Cross(position, tangent) * (cellAngle * plateSpeed * 0.5f);
                axis[free] = omega.sqrMagnitude > 1e-12f ? omega.normalized : EpochAxis(free, epoch);
                rate[free] = omega.magnitude;
                acc[free] = 0f;
                activePlates[free] = true;
                return;
            }

            if (activeCount <= 2) return;
            var contacts = new int[PlateCount * PlateCount];
            var difference = new float[PlateCount * PlateCount];
            for (int c = 0; c < M; c++)
            {
                int p = plate[c];
                for (int k = 0; k < 4; k++)
                {
                    int n = G.Nbr[c * 4 + k];
                    if (n < 0 || n <= c || plate[n] == p) continue;
                    int q = plate[n], pair = Mathf.Min(p, q) * PlateCount + Mathf.Max(p, q);
                    Vector3 delta = axis[p] * rate[p] - axis[q] * rate[q];
                    difference[pair] += Vector3.Cross(delta, G.Dir[c]).magnitude;
                    contacts[pair]++;
                }
            }
            int first = -1, second = -1;
            float closest = 0.25f * cellAngle * plateSpeed;
            for (int p = 0; p < PlateCount; p++)
                for (int q = p + 1; q < PlateCount; q++)
                {
                    int pair = p * PlateCount + q;
                    if (contacts[pair] < 2) continue;
                    float relative = difference[pair] / contacts[pair];
                    if (relative < closest) { closest = relative; first = p; second = q; }
                }
            if (first < 0) return;
            Vector3 merged = (axis[first] * rate[first] * sizes[first] + axis[second] * rate[second] * sizes[second]) /
                (sizes[first] + sizes[second]);
            if (merged.sqrMagnitude > 1e-12f) axis[first] = merged.normalized;
            rate[first] = merged.magnitude;
            activePlates[second] = false;
            acc[second] = 0f;
        }
    }
}
    