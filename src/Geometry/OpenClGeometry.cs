using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace RunoutSw
{
    internal sealed class OpenClGeometry : IDisposable
    {
        private static readonly IntPtr Zero = IntPtr.Zero;
        private const string Library = "OpenCL.dll";
        private const DllImportSearchPath Search = DllImportSearchPath.System32;
        private IntPtr context, queue, program, kernel, input, output;
        private readonly double[] results;
        internal string Name { get; private set; }

        internal OpenClGeometry(int capacity)
        {
            results = new double[capacity];
            try
            {
                IntPtr device = SelectGpu();
                int status;
                context = clCreateContext(Zero, 1, ref device, Zero, Zero, out status);
                Check(status, "context");
                queue = clCreateCommandQueue(context, device, 0, out status);
                Check(status, "queue");
                var assembly = typeof(OpenClGeometry).Assembly;
                var resource = assembly.GetManifestResourceNames()
                    .SingleOrDefault(n => n == "Geometry.cl" || n.EndsWith(".Geometry.cl", StringComparison.Ordinal));
                if (resource == null) throw new InvalidOperationException("Geometry.cl が見つかりません。");
                string source;
                using (var reader = new StreamReader(assembly.GetManifestResourceStream(resource)))
                    source = reader.ReadToEnd();
                program = clCreateProgramWithSource(context, 1, new[] { source }, Zero, out status);
                Check(status, "program");
                status = clBuildProgram(program, 1, ref device, "-cl-std=CL1.2", Zero, Zero);
                if (status != 0)
                {
                    IntPtr size;
                    clGetProgramBuildInfo(program, device, 0x1183, Zero, null, out size);
                    var log = new byte[Math.Min(size.ToInt64(), 1048576)];
                    if (log.Length > 0)
                        clGetProgramBuildInfo(program, device, 0x1183, new IntPtr(log.Length), log, out size);
                    Check(status, "build " + Encoding.UTF8.GetString(log).TrimEnd('\0'));
                }
                kernel = clCreateKernel(program, "triangle_pairs", out status);
                Check(status, "kernel");
                input = clCreateBuffer(context, 4, new IntPtr(capacity * 18 * sizeof(double)), Zero, out status);
                Check(status, "input");
                output = clCreateBuffer(context, 2, new IntPtr(capacity * sizeof(double)), Zero, out status);
                Check(status, "output");
                Check(SetBuffer(kernel, 0, new IntPtr(IntPtr.Size), ref input), "input arg");
                Check(SetBuffer(kernel, 1, new IntPtr(IntPtr.Size), ref output), "output arg");
            }
            catch (Exception ex)
            {
                Dispose();
                if (ex is InvalidOperationException) throw;
                throw new InvalidOperationException("OpenCL 初期化エラー " + ex.Message, ex);
            }
        }

        private IntPtr SelectGpu()
        {
            uint count;
            Check(clGetPlatformIDs(0, null, out count), "platform count");
            var platforms = new IntPtr[count];
            Check(clGetPlatformIDs(count, platforms, out count), "platforms");
            var selected = Zero;
            foreach (IntPtr platform in platforms)
            {
                const ulong gpu = 4;
                if (clGetDeviceIDs(platform, gpu, 0, null, out count) != 0 || count == 0) continue;
                var devices = new IntPtr[count];
                Check(clGetDeviceIDs(platform, gpu, count, devices, out count), "devices");
                foreach (IntPtr device in devices)
                {
                    var caps = new byte[8];
                    if (clGetDeviceInfo(device, 0x1032, new IntPtr(caps.Length), caps, Zero) != 0 ||
                        BitConverter.ToUInt64(caps, 0) == 0) continue;
                    var bytes = new byte[1024];
                    Check(clGetDeviceInfo(device, 0x102B, new IntPtr(bytes.Length), bytes, Zero), "name");
                    Name = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                    selected = device;
                    if (Name.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0) return selected;
                }
            }
            if (selected == Zero) throw new InvalidOperationException("倍精度対応の OpenCL GPU が見つかりません。");
            return selected;
        }

        private static void Check(int status, string op)
        {
            if (status != 0) throw new InvalidOperationException("OpenCL " + op + " (" + status + ")");
        }

        private void Scalar(uint index, double value)
        {
            Check(SetDouble(kernel, index, new IntPtr(sizeof(double)), ref value), "argument");
        }

        internal double ResultAt(int index) => results[index];

        internal double Run(double[] pairs, int count, Point3 delta, double? clearance, double releaseLength)
        {
            Scalar(2, delta.X);
            Scalar(3, delta.Y);
            Scalar(4, delta.Z);
            Scalar(5, clearance ?? -1);
            Scalar(6, releaseLength);
            Check(clEnqueueWriteBuffer(queue, input, 1, Zero, new IntPtr(count * 18 * sizeof(double)), pairs,
                0, Zero, Zero), "upload");
            var global = new IntPtr(count);
            Check(clEnqueueNDRangeKernel(queue, kernel, 1, Zero, ref global, Zero, 0, Zero, Zero), "dispatch");
            Check(clEnqueueReadBuffer(queue, output, 1, Zero, new IntPtr(count * sizeof(double)), results,
                0, Zero, Zero), "readback");
            double best = double.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                double v = results[i];
                if (!(v >= 0) || (!clearance.HasValue && double.IsInfinity(v)) ||
                    (clearance.HasValue && v > 1 && !double.IsPositiveInfinity(v)))
                    throw new InvalidOperationException("GPU が三角形間の判定を確定できませんでした。");
                if (v < best) best = v;
            }
            return best;
        }

        public void Dispose()
        {
            if (output != Zero) { clReleaseMemObject(output); output = Zero; }
            if (input != Zero) { clReleaseMemObject(input); input = Zero; }
            if (kernel != Zero) { clReleaseKernel(kernel); kernel = Zero; }
            if (program != Zero) { clReleaseProgram(program); program = Zero; }
            if (queue != Zero) { clReleaseCommandQueue(queue); queue = Zero; }
            if (context != Zero) { clReleaseContext(context); context = Zero; }
        }

        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clGetPlatformIDs(uint n, [Out] IntPtr[] platforms, out uint count);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clGetDeviceIDs(IntPtr platform, ulong type, uint n, [Out] IntPtr[] devices, out uint count);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clGetDeviceInfo(IntPtr device, uint key, IntPtr size, [Out] byte[] data, IntPtr used);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern IntPtr clCreateContext(IntPtr props, uint n, ref IntPtr device, IntPtr cb, IntPtr user, out int err);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern IntPtr clCreateCommandQueue(IntPtr context, IntPtr device, ulong props, out int err);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern IntPtr clCreateProgramWithSource(IntPtr context, uint n, [In] string[] source, IntPtr sizes, out int err);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clBuildProgram(IntPtr program, uint n, ref IntPtr device, string args, IntPtr cb, IntPtr user);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clGetProgramBuildInfo(IntPtr program, IntPtr device, uint key, IntPtr size, [Out] byte[] data, out IntPtr used);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern IntPtr clCreateKernel(IntPtr program, string name, out int err);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern IntPtr clCreateBuffer(IntPtr context, ulong flags, IntPtr size, IntPtr data, out int err);
        [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "clSetKernelArg")]
        private static extern int SetBuffer(IntPtr kernel, uint index, IntPtr size, ref IntPtr value);
        [DefaultDllImportSearchPaths(Search), DllImport(Library, EntryPoint = "clSetKernelArg")]
        private static extern int SetDouble(IntPtr kernel, uint index, IntPtr size, ref double value);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clEnqueueWriteBuffer(IntPtr queue, IntPtr buffer, uint block, IntPtr start, IntPtr bytes,
            [In] double[] data, uint n, IntPtr wait, IntPtr ev);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clEnqueueReadBuffer(IntPtr queue, IntPtr buffer, uint block, IntPtr start, IntPtr bytes,
            [Out] double[] data, uint n, IntPtr wait, IntPtr ev);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clEnqueueNDRangeKernel(IntPtr queue, IntPtr kernel, uint dims, IntPtr start,
            ref IntPtr global, IntPtr local, uint n, IntPtr wait, IntPtr ev);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clReleaseMemObject(IntPtr mem);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clReleaseKernel(IntPtr kernel);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clReleaseProgram(IntPtr program);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clReleaseCommandQueue(IntPtr queue);
        [DefaultDllImportSearchPaths(Search), DllImport(Library)]
        private static extern int clReleaseContext(IntPtr context);
    }
}
