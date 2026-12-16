using System.Numerics;

namespace Ilsan.DataMatrix;

public static partial class FormatDecoder
{
    // En TRAZA el campo más difícil varía de una foto a otra. Conservar el cubo
    // normal completo y gastar el resto donde dos valores tienen buen rango.
    // La ampliación excluye el cubo ya evaluado.
    internal static int[] Plan(int a, int b, int c, bool extra)
    {
        var list = new List<int>(extra ? 300000 : 66000);
        for (int i = 0; i < a; i++)
            for (int k = 0; k < c; k++)
            {
                int normal = i < 28 && k < 28 ? Math.Min(28, b) : 0;
                int end = extra ? Math.Max(normal, Math.Min(b, 4096 / ((i + 1) * (k + 1)))) : normal;
                for (int j = extra ? normal : 0; j < end; j++)
                {
                    list.Add(i);
                    list.Add(a + j);
                    list.Add(a + b + k);
                }
            }
        return list.ToArray();
    }

    // La predicción es lineal. Precalcular el término cuadrático de cada par
    // de bloques de cuatro módulos permite usar exactamente las mismas tablas
    // en GPU y CPU. Los módulos constantes se suman una sola vez por foto.
    internal sealed record ScoreTables(int Groups, byte[] Masks, double[] Terms, int[] Pairs,
        double[] Cross, double[] Constants)
    {
        public double Cpu(int[] plan, int id, Span<byte> bits)
        {
            int a = plan[3 * id] * Groups, b = plan[3 * id + 1] * Groups, c = plan[3 * id + 2] * Groups;
            double sp = Constants[0], spy = Constants[1], spp = Constants[2];
            for (int g = 0; g < Groups; g++)
            {
                byte v = (byte)(Masks[a + g] ^ Masks[b + g] ^ Masks[c + g]);
                bits[g] = v;
                int t = (16 * g + v) * 3;
                sp += Terms[t]; spy += Terms[t + 1]; spp += Terms[t + 2];
            }
            for (int j = 0; j < Pairs.Length; j++)
            {
                int p = Pairs[j];
                spp += Cross[j * 256 + bits[p >> 8] * 16 + bits[p & 255]];
            }
            double n = Constants[3], sy = Constants[4];
            double cov = spy - sp * sy / n, variance = spp - sp * sp / n;
            return n < 50 || cov >= 0 || variance <= 1e-9 ? double.MaxValue
                : (Constants[5] - sy * sy / n - cov * cov / variance) / n;
        }
    }

    private static ScoreTables Tables(DataFormat format, Fit fit, int[][] top)
    {
        var varying = Enumerable.Range(0, fit.N).Where(j => format.Expected[j] is > 0 and < 1).ToArray();
        int groups = (varying.Length + 3) / 4;
        var index = new int[fit.N];
        Array.Fill(index, -1);
        for (int i = 0; i < varying.Length; i++) index[varying[i]] = i;
        byte[] masks = new byte[top.Sum(a => a.Length) * groups];
        int offset = 0;
        for (int f = 0; f < 3; f++)
        {
            foreach (int choice in top[f])
            {
                if (f == 0)
                    for (int i = 0; i < varying.Length; i++)
                        if (format.Base[varying[i]]) masks[offset + i / 4] |= (byte)(1 << (i % 4));
                foreach (int j in format.Delta(format.Fields[f], choice))
                {
                    int i = index[j];
                    if (i >= 0) masks[offset + i / 4] ^= (byte)(1 << (i % 4));
                }
                offset += groups;
            }
        }

        var constants = new double[] { 0, 0, 0, fit.Count, fit.SumY, fit.SumYY };
        var lin = new double[varying.Length];
        var gram = new double[varying.Length, varying.Length];
        for (int j = 0; j < fit.N; j++)
        {
            int x = index[j];
            if (x < 0)
            {
                if (format.Expected[j] == 0) continue;
                constants[0] += fit.S[j]; constants[1] += fit.C[j];
            }
            foreach (var (k, value) in fit.Neighbors[j])
            {
                int y = index[k];
                if (y < 0 && format.Expected[k] == 0) continue;
                if (x < 0 && y < 0) constants[2] += value;
                else if (x < 0 || y < 0 || x == y) lin[Math.Max(x, y)] += value;
                else gram[Math.Min(x, y), Math.Max(x, y)] += value;
            }
        }
        var terms = new double[groups * 16 * 3];
        var pairs = new List<int>();
        var cross = new List<double>();
        for (int g = 0; g < groups; g++)
        {
            int end = Math.Min(varying.Length, 4 * g + 4);
            for (int v = 1; v < 16; v++)
            {
                int start = 3 * (16 * g + v);
                for (int i = g * 4; i < end; i++)
                {
                    if ((v & (1 << (i % 4))) == 0) continue;
                    terms[start] += fit.S[varying[i]];
                    terms[start + 1] += fit.C[varying[i]];
                    terms[start + 2] += lin[i];
                    for (int j = i + 1; j < end; j++)
                        if ((v & (1 << (j % 4))) != 0) terms[start + 2] += gram[i, j];
                }
            }
            for (int h = g + 1; h < groups; h++)
            {
                int limit = Math.Min(varying.Length, 4 * h + 4);
                bool any = false;
                for (int i = g * 4; i < end; i++)
                    for (int j = h * 4; j < limit; j++) any |= gram[i, j] != 0;
                if (!any) continue;
                pairs.Add((g << 8) | h);
                var block = new double[256];
                for (int v = 1; v < 16; v++)
                {
                    int i = g * 4 + BitOperations.TrailingZeroCount((uint)v);
                    for (int w = 1; w < 16; w++)
                    {
                        double value = block[(v & (v - 1)) * 16 + w];
                        for (int j = h * 4; j < limit; j++)
                            if ((w & (1 << (j % 4))) != 0) value += gram[i, j];
                        block[v * 16 + w] = value;
                    }
                }
                cross.AddRange(block);
            }
        }
        return new(groups, masks, terms, pairs.ToArray(), cross.ToArray(), constants);
    }

    // Los 100 000 valores de cinco cifras reutilizan los mismos pares de dígitos.
    // Tabular la contribución de cada codeword y de sus interacciones una vez
    // evita volver a recorrer todos los pares de módulos para cada valor.
    private static double[] ScoreField(DataFormat.Field field, int[] modules, float[] expected, Fit fit,
        double[] ge, double baseSum, double baseY, double baseSquare)
    {
        int words = field.Positions.Length;
        var delta = new double[words * 256 * 8];
        var sum = new double[words * 256];
        var sumY = new double[sum.Length];
        var square = new double[sum.Length];
        var pairs = new List<(int I, int J, double[] Cost)>();
        var values = new HashSet<int>[words];
        Span<double> stackRow = stackalloc double[8];
        for (int i = 0; i < words; i++)
        {
            values[i] = new HashSet<int>();
            foreach (var row in field.Values) values[i].Add(row[i]);
            foreach (int v in values[i])
            {
                int id = i * 256 + v;
                for (int bit = 0; bit < 8; bit++)
                {
                    int mod = modules[i * 8 + bit];
                    double d = ((v >> (7 - bit)) & 1) - expected[mod];
                    delta[id * 8 + bit] = d;
                    sum[id] += d * fit.S[mod];
                    sumY[id] += d * fit.C[mod];
                    square[id] += 2 * d * ge[mod];
                }
            }
            for (int j = 0; j <= i; j++)
            {
                var interaction = i == j ? null : new double[256 * 256];
                foreach (int v in values[i])
                {
                    int id = i * 256 + v;
                    Span<double> row = stackRow;
                    for (int b = 0; b < 8; b++)
                    {
                        int mod = modules[j * 8 + b];
                        double acc = 0;
                        for (int a = 0; a < 8; a++) acc += delta[id * 8 + a] * fit.G[modules[i * 8 + a] * fit.N + mod];
                        row[b] = acc;
                    }
                    if (i == j)
                    {
                        for (int b = 0; b < 8; b++) square[id] += row[b] * delta[id * 8 + b];
                    }
                    else foreach (int u in values[j])
                    {
                        double acc = 0;
                        for (int b = 0; b < 8; b++) acc += row[b] * delta[(j * 256 + u) * 8 + b];
                        interaction![v * 256 + u] = 2 * acc;
                    }
                }
                if (interaction != null) pairs.Add((i, j, interaction));
            }
        }
        var scores = new double[field.Values.Length];
        for (int o = 0; o < scores.Length; o++)
        {
            int[] row = field.Values[o];
            double sp = baseSum, spy = baseY, spp = baseSquare;
            for (int i = 0; i < words; i++)
            {
                int id = i * 256 + row[i];
                sp += sum[id]; spy += sumY[id]; spp += square[id];
            }
            foreach (var (i, j, cost) in pairs) spp += cost[row[i] * 256 + row[j]];
            scores[o] = fit.Residual(sp, spy, spp);
        }
        return scores;
    }

    private static Found? RankThree(DataFormat format, Fit fit, int[][] top, FormatOptions options)
    {
        var tables = Tables(format, fit, top);
        var scratch = new byte[tables.Groups];
        long attempts = 0;
        double best = double.MaxValue, second = double.MaxValue;
        int[]? winner = null, runnerUp = null;
        Found? Run(bool extended)
        {
            int[] plan = Plan(top[0].Length, top[1].Length, top[2].Length, extended);
            int count = plan.Length / 3;
            if (count == 0) return null;
            attempts += count;
            string engine = "CPU";
            double[] scores = new double[count];
            bool gpu = options.UseGpu && OpenClScores.TryScore(tables, plan, scores, out engine);
            if (!gpu)
            {
                Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
                {
                    scores[i] = tables.Cpu(plan, i, stackalloc byte[tables.Groups]);
                });
            }
            int a = -1, b = -1;
            for (int i = 0; i < count; i++)
            {
                if (!double.IsFinite(scores[i]) || scores[i] == double.MaxValue) continue;
                if (a < 0 || scores[i] < scores[a]) { b = a; a = i; }
                else if (b < 0 || scores[i] < scores[b]) b = i;
            }
            // Unir ambos pares sin volver a puntuar el cubo normal.
            foreach (int id in new[] { a, b })
            {
                if (id < 0) continue;
                double error = tables.Cpu(plan, id, scratch);
                if (error < best) { second = best; runnerUp = winner; best = error; winner = Pick(id); }
                else if (error < second) { second = error; runnerUp = Pick(id); }
            }
            if (winner == null || runnerUp == null || best <= 0 || !double.IsFinite(second)) return null;
            int[] Pick(int id) => [top[0][plan[3*id]], top[1][plan[3*id+1]-top[0].Length],
                top[2][plan[3*id+2]-top[0].Length-top[1].Length]];
            return new Found(winner, runnerUp, second / best, attempts) { Engine = engine, Expanded = extended, Evaluated = attempts };
        }
        var first = Run(false);
        return options.Adaptive && !(first?.Margin >= MinMargin) ? Run(true) ?? first : first;
    }
}
