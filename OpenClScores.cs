using System.Runtime.InteropServices;
using System.Text;

namespace Ilsan.DataMatrix;

// Un contexto por proceso. Se serializa solo el envío a la GPU. La preparación
// y la comprobación de los finalistas son independientes en cada lector.
internal sealed class OpenClScores : IDisposable
{
    private const string Dll = "OpenCL.dll";
    private static readonly object Gate = new();
    private static OpenClScores? shared;
    private static string? failure;
    private nint context, queue, program, kernel;
    private string name = "";

    private const string Source = """
        #pragma OPENCL EXTENSION cl_khr_fp64 : enable
        #pragma OPENCL FP_CONTRACT OFF
        __kernel void score(__global const uchar *masks, __global const double *terms,
            __global const int *pairs, __global const double *crosses,
            __global const double *k, __global const int *plan, __global double *out,
            int groups, int npairs)
        {
            int id = get_global_id(0);
            int a = plan[id*3]*groups, b = plan[id*3+1]*groups, c = plan[id*3+2]*groups;
            uchar bits[128];
            double sp=k[0], spy=k[1], spp=k[2];
            for(int g=0;g<groups;g++) {
                uchar v=masks[a+g]^masks[b+g]^masks[c+g];
                bits[g]=v;
                int t=(16*g+v)*3;
                sp+=terms[t]; spy+=terms[t+1]; spp+=terms[t+2];
            }
            for(int j=0;j<npairs;j++) {
                int p=pairs[j];
                spp+=crosses[j*256+bits[p>>8]*16+bits[p&255]];
            }
            double n=k[3], sy=k[4], cov=spy-sp*sy/n, variance=spp-sp*sp/n;
            out[id]=n<50 || cov>=0 || variance<=1.0e-9 ? DBL_MAX :
                (k[5]-sy*sy/n-cov*cov/variance)/n;
        }
        """;

    public static bool TryScore(FormatDecoder.ScoreTables data, int[] plan, double[] scores, out string engine)
    {
        engine = "CPU";
        if (!OperatingSystem.IsWindows() || data.Groups is < 1 or > 128 || data.Pairs.Length == 0) return false;
        lock (Gate)
        {
            if (failure != null) { engine = "CPU · " + failure; return false; }
            try
            {
                if (shared == null)
                {
                    shared = new OpenClScores();
                    shared.Open();
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Gate) shared?.Dispose(); };
                }
                shared.Execute(data, plan, scores);
                var bits = new byte[data.Groups];
                for (int i = 0; i < scores.Length; i += Math.Max(1, scores.Length / 8))
                {
                    double reference = data.Cpu(plan, i, bits);
                    if (!double.IsFinite(scores[i]) || Math.Abs(reference - scores[i]) > 1e-6 * Math.Max(1, Math.Abs(reference)))
                        throw new InvalidOperationException("Discrepancia OpenCL");
                }
                engine = "GPU · " + shared.name;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
                BadImageFormatException or InvalidOperationException or ExternalException)
            {
                failure = ex is InvalidOperationException ? ex.Message : "OpenCL no disponible";
                shared?.Dispose();
                shared = null;
                engine = "CPU · " + failure;
                return false;
            }
        }
    }

    private static void Ok(int code)
    {
        if (code != 0) throw new InvalidOperationException($"OpenCL {code}");
    }

    private static string Info(nint device, uint key)
    {
        Ok(clGetDeviceInfo(device, key, 0, null, out var size));
        var bytes = new byte[checked((int)size)];
        Ok(clGetDeviceInfo(device, key, size, bytes, out _));
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private void Open()
    {
        Ok(clGetPlatformIDs(0, null, out uint count));
        var platforms = new nint[count];
        Ok(clGetPlatformIDs(count, platforms, out _));
        var available = new List<(nint device, string name)>();
        foreach (var platform in platforms)
        {
            if (clGetDeviceIDs(platform, 4, 0, null, out uint n) != 0 || n == 0) continue;
            var devices = new nint[n];
            if (clGetDeviceIDs(platform, 4, n, devices, out _) != 0) continue;
            foreach (var device in devices)
            {
                try
                {
                    if (Info(device, 0x1030).Contains("cl_khr_fp64", StringComparison.Ordinal))
                        available.Add((device, Info(device, 0x102B)));
                }
                catch (InvalidOperationException) { }
            }
        }
        if (available.Count == 0) throw new InvalidOperationException("Sin GPU OpenCL de doble precisión");
        var pick = available.OrderByDescending(p => p.name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)).First();
        name = pick.name;
        nint[] selected = [pick.device];
        context = clCreateContext(0, 1, selected, 0, 0, out int e); Ok(e);
        queue = clCreateCommandQueue(context, pick.device, 0, out e); Ok(e);
        var source = Marshal.StringToHGlobalAnsi(Source);
        try { program = clCreateProgramWithSource(context, 1, [source], 0, out e); Ok(e); }
        finally { Marshal.FreeHGlobal(source); }
        Ok(clBuildProgram(program, 1, selected, "-cl-std=CL1.2", 0, 0));
        kernel = clCreateKernel(program, "score", out e); Ok(e);
    }

    private void Execute(FormatDecoder.ScoreTables t, int[] plan, double[] scores)
    {
        Array[] inputs = [t.Masks, t.Terms, t.Pairs, t.Cross, t.Constants, plan, scores];
        var buffers = new nint[inputs.Length];
        try
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                var pin = GCHandle.Alloc(inputs[i], GCHandleType.Pinned);
                try
                {
                    bool output = i == 6;
                    buffers[i] = clCreateBuffer(context, output ? 2UL : 36UL, (nuint)Buffer.ByteLength(inputs[i]),
                        output ? 0 : pin.AddrOfPinnedObject(), out int e);
                    Ok(e);
                    Ok(clSetKernelArg(kernel, (uint)i, (nuint)IntPtr.Size, ref buffers[i]));
                }
                finally { pin.Free(); }
            }
            int groups = t.Groups, pairs = t.Pairs.Length;
            Ok(SetInt(kernel, 7, 4, ref groups)); Ok(SetInt(kernel, 8, 4, ref pairs));
            Ok(clEnqueueNDRangeKernel(queue, kernel, 1, 0, [(nuint)scores.Length], 0, 0, 0, 0));
            Ok(clEnqueueReadBuffer(queue, buffers[6], 1, 0, (nuint)Buffer.ByteLength(scores), scores, 0, 0, 0));
        }
        finally { foreach (var b in buffers) if (b != 0) clReleaseMemObject(b); }
    }

    public void Dispose()
    {
        if (kernel != 0) clReleaseKernel(kernel);
        if (program != 0) clReleaseProgram(program);
        if (queue != 0) clReleaseCommandQueue(queue);
        if (context != 0) clReleaseContext(context);
        kernel = program = queue = context = 0;
    }

    [DllImport(Dll)] static extern int clGetPlatformIDs(uint n, [Out] nint[]? ids, out uint count);
    [DllImport(Dll)] static extern int clGetDeviceIDs(nint p, ulong kind, uint n, [Out] nint[]? ids, out uint count);
    [DllImport(Dll)] static extern int clGetDeviceInfo(nint d, uint key, nuint size, [Out] byte[]? bytes, out nuint length);
    [DllImport(Dll)] static extern nint clCreateContext(nint props, uint count, nint[] devices, nint callback, nint data, out int error);
    [DllImport(Dll)] static extern nint clCreateCommandQueue(nint context, nint device, ulong flags, out int error);
    [DllImport(Dll)] static extern nint clCreateProgramWithSource(nint context, uint count, nint[] sources, nint sizes, out int error);
    [DllImport(Dll)] static extern int clBuildProgram(nint program, uint n, nint[] devices, string options, nint callback, nint data);
    [DllImport(Dll)] static extern nint clCreateKernel(nint program, string name, out int error);
    [DllImport(Dll)] static extern nint clCreateBuffer(nint context, ulong flags, nuint size, nint data, out int error);
    [DllImport(Dll)] static extern int clSetKernelArg(nint kernel, uint id, nuint size, ref nint value);
    [DllImport(Dll, EntryPoint = "clSetKernelArg")] static extern int SetInt(nint kernel, uint id, nuint size, ref int value);
    [DllImport(Dll)] static extern int clEnqueueNDRangeKernel(nint queue, nint kernel, uint dimensions, nint offset, nuint[] global, nint local, uint n, nint waits, nint evt);
    [DllImport(Dll)] static extern int clEnqueueReadBuffer(nint queue, nint buffer, uint block, nuint offset, nuint size, [Out] double[] data, uint n, nint waits, nint evt);
    [DllImport(Dll)] static extern int clReleaseMemObject(nint buffer);
    [DllImport(Dll)] static extern int clReleaseKernel(nint kernel);
    [DllImport(Dll)] static extern int clReleaseProgram(nint program);
    [DllImport(Dll)] static extern int clReleaseCommandQueue(nint queue);
    [DllImport(Dll)] static extern int clReleaseContext(nint context);
}
