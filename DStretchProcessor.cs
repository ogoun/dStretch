namespace NasaApp;

public enum DStretchMode
{
    Rgb,
    Xplor
}

public static class DStretchProcessor
{
    private const double TargetMean = 127.5;
    private const double TargetStandardDeviation = 50.0;
    private const double XplorBaseScale = 30.0;

    private static readonly YxxColorSpace[] XplorColorSpaces =
    {
        new("YRD", 2.0, 1.0, 0.4),
        new("YBK", 1.5, 0.2, 1.6),
        new("YRE", 8.0, 1.0, 0.4),
        new("YYE", 2.0, 2.0, 1.0)
    };

    public static DStretchResult Process(byte[] bgraPixels, int width, int height) =>
        Process(bgraPixels, width, height, DStretchMode.Rgb);

    public static DStretchResult Process(
        byte[] bgraPixels,
        int width,
        int height,
        DStretchMode mode,
        double scale = 15.0,
        double xplorS1 = -0.55,
        double xplorS2 = -0.55)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
            throw new ArgumentException("Размер изображения должен быть положительным.");

        int stride = checked(width * 4);
        int expectedLength = checked(stride * height);
        if (bgraPixels.Length != expectedLength)
            throw new ArgumentException("Размер буфера не соответствует размерам изображения.", nameof(bgraPixels));

        return mode switch
        {
            DStretchMode.Rgb => ProcessRgb(bgraPixels, width, height, stride),
            DStretchMode.Xplor => ProcessXplor(bgraPixels, width, height, stride, scale, xplorS1, xplorS2),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }

    private static DStretchResult ProcessRgb(byte[] bgraPixels, int width, int height, int stride)
    {
        int step = ((width + 2) / 3) * ((height + 2) / 3) >= 1000 ? 3 : 1;
        ChannelStatistics statistics = CollectStatistics(bgraPixels, width, height, stride, step);
        if (statistics.SampleCount < 1000 && step != 1)
            statistics = CollectStatistics(bgraPixels, width, height, stride, 1);
        EnsureEnoughSamples(statistics);

        double[] means = GetMeans(statistics);
        double[,] covariance = GetCovariance(statistics);
        EigenDecomposition eigen = JacobiEigenDecomposition(covariance);
        if (eigen.Values.Max() < 1e-10)
            throw new InvalidOperationException("Изображение однородно: цветовые вариации отсутствуют.");

        double[] scales = eigen.Values
            .Select(value => value > 1e-10 ? TargetStandardDeviation / Math.Sqrt(value) : 0.0)
            .ToArray();
        double[,] transform = ReconstructTransform(eigen.Vectors, scales);
        double[] offsets = GetOffsets(transform, means, TargetMean);
        byte[] output = ApplyTransform(bgraPixels, transform, offsets, round: true);

        return new DStretchResult(output, statistics.SampleCount, eigen.Values, transform);
    }

    private static DStretchResult ProcessXplor(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        double scale,
        double xplorS1,
        double xplorS2)
    {
        if (!double.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(scale), "Масштаб должен быть положительным числом.");
        if (!double.IsFinite(xplorS1) || xplorS1 < -1.0 || xplorS1 > 1.0)
            throw new ArgumentOutOfRangeException(nameof(xplorS1), "Параметр S1 должен быть в диапазоне от -1 до 1.");
        if (!double.IsFinite(xplorS2) || xplorS2 < -1.0 || xplorS2 > 1.0)
            throw new ArgumentOutOfRangeException(nameof(xplorS2), "Параметр S2 должен быть в диапазоне от -1 до 1.");

        int step = width > 600 && height > 600 ? Math.Min(width / 600, height / 600) : 1;
        ChannelStatistics rgbStatistics = CollectStatistics(bgraPixels, width, height, stride, step);
        EnsureEnoughSamples(rgbStatistics);

        double[][,] matrices = new double[4][,];
        double[] firstEigenvalues = Array.Empty<double>();
        for (int index = 0; index < XplorColorSpaces.Length; index++)
        {
            YxxColorSpace colorSpace = XplorColorSpaces[index];
            ChannelStatistics statistics = CollectStatistics(
                bgraPixels, width, height, stride, step, colorSpace);
            EigenDecomposition eigen = JacobiEigenDecomposition(GetCovariance(statistics));
            double[] scales = eigen.Values.Select(value =>
            {
                double adjusted = Math.Abs(value) < 1e-8 ? 1e-8 : value;
                return XplorBaseScale / Math.Sqrt(Math.Abs(adjusted));
            }).ToArray();
            double[,] yxxTransform = ReconstructTransform(eigen.Vectors, scales);
            matrices[index] = YxxToRgb(yxxTransform, colorSpace);
            if (index == 0)
                firstEigenvalues = eigen.Values;
        }

        double[,] transform = new double[3, 3];
        double finalScale = scale / 10.0;
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                double left = matrices[0][row, column] * (1.0 - xplorS2)
                    + matrices[2][row, column] * xplorS2;
                double right = matrices[1][row, column] * (1.0 - xplorS2)
                    + matrices[3][row, column] * xplorS2;
                transform[row, column] = (left * (1.0 - xplorS1) + right * xplorS1) * finalScale;
            }
        }

        double[] means = GetMeans(rgbStatistics);
        double[] offsets = GetOffsets(transform, means, null);
        byte[] output = ApplyTransform(bgraPixels, transform, offsets, round: false);
        return new DStretchResult(output, rgbStatistics.SampleCount, firstEigenvalues, transform);
    }

    private static ChannelStatistics CollectStatistics(
        byte[] pixels,
        int width,
        int height,
        int stride,
        int step,
        YxxColorSpace? colorSpace = null)
    {
        double[] sums = new double[3];
        double[,] products = new double[3, 3];
        long sampleCount = 0;

        for (int y = 0; y < height; y += step)
        {
            for (int x = 0; x < width; x += step)
            {
                int index = y * stride + x * 4;
                if (pixels[index + 3] == 0)
                    continue;

                double[] channels =
                {
                    pixels[index + 2],
                    pixels[index + 1],
                    pixels[index]
                };
                if (colorSpace is not null)
                {
                    double luminance = 0.299 * channels[0] + 0.587 * channels[1] + 0.114 * channels[2];
                    double u = colorSpace.YMultiplier * (channels[2] - colorSpace.UMultiplier * luminance);
                    double v = colorSpace.YMultiplier * (channels[0] - colorSpace.VMultiplier * luminance);
                    channels[0] = luminance;
                    channels[1] = u;
                    channels[2] = v;
                }

                for (int row = 0; row < 3; row++)
                {
                    sums[row] += channels[row];
                    for (int column = 0; column < 3; column++)
                        products[row, column] += channels[row] * channels[column];
                }
                sampleCount++;
            }
        }

        return new ChannelStatistics(sums, products, sampleCount);
    }

    private static double[] GetMeans(ChannelStatistics statistics) =>
        statistics.Sums.Select(sum => sum / statistics.SampleCount).ToArray();

    private static double[,] GetCovariance(ChannelStatistics statistics)
    {
        double[,] covariance = new double[3, 3];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                covariance[row, column] =
                    (statistics.Products[row, column]
                     - statistics.Sums[row] * statistics.Sums[column] / statistics.SampleCount)
                    / (statistics.SampleCount - 1);
            }
        }
        return covariance;
    }

    private static void EnsureEnoughSamples(ChannelStatistics statistics)
    {
        if (statistics.SampleCount < 2)
            throw new InvalidOperationException("Для обработки нужны хотя бы два непрозрачных пикселя.");
    }

    private static double[,] ReconstructTransform(double[,] vectors, double[] scales)
    {
        double[,] transform = new double[3, 3];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                for (int component = 0; component < 3; component++)
                {
                    transform[row, column] += vectors[row, component]
                        * scales[component]
                        * vectors[column, component];
                }
            }
        }
        return transform;
    }

    private static double[,] YxxToRgb(double[,] transform, YxxColorSpace colorSpace)
    {
        const double redLuminance = 0.299;
        const double greenLuminance = 0.587;
        const double blueLuminance = 0.114;
        double yMultiplier = colorSpace.YMultiplier;
        double uMultiplier = colorSpace.UMultiplier;
        double vMultiplier = colorSpace.VMultiplier;

        double[,] forward =
        {
            { redLuminance, greenLuminance, blueLuminance },
            {
                -yMultiplier * uMultiplier * redLuminance,
                -yMultiplier * uMultiplier * greenLuminance,
                yMultiplier * (1.0 - uMultiplier * blueLuminance)
            },
            {
                yMultiplier * (1.0 - vMultiplier * redLuminance),
                -yMultiplier * vMultiplier * greenLuminance,
                -yMultiplier * vMultiplier * blueLuminance
            }
        };
        double[,] inverse =
        {
            { vMultiplier, 0.0, 1.0 / yMultiplier },
            {
                (1.0 - redLuminance * vMultiplier - blueLuminance * uMultiplier) / greenLuminance,
                -blueLuminance / (yMultiplier * greenLuminance),
                -redLuminance / (yMultiplier * greenLuminance)
            },
            { uMultiplier, 1.0 / yMultiplier, 0.0 }
        };

        return Multiply(Multiply(inverse, transform), forward);
    }

    private static double[,] Multiply(double[,] left, double[,] right)
    {
        double[,] result = new double[3, 3];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                for (int index = 0; index < 3; index++)
                    result[row, column] += left[row, index] * right[index, column];
            }
        }
        return result;
    }

    private static double[] GetOffsets(double[,] transform, double[] means, double? targetMean)
    {
        double[] offsets = new double[3];
        for (int row = 0; row < 3; row++)
        {
            offsets[row] = targetMean ?? means[row];
            for (int column = 0; column < 3; column++)
                offsets[row] -= transform[row, column] * means[column];
        }
        return offsets;
    }

    private static byte[] ApplyTransform(
        byte[] pixels,
        double[,] transform,
        double[] offsets,
        bool round)
    {
        byte[] output = new byte[pixels.Length];
        for (int index = 0; index < pixels.Length; index += 4)
        {
            byte alpha = pixels[index + 3];
            output[index + 3] = alpha;
            if (alpha == 0)
                continue;

            double red = transform[0, 0] * pixels[index + 2]
                + transform[0, 1] * pixels[index + 1]
                + transform[0, 2] * pixels[index]
                + offsets[0];
            double green = transform[1, 0] * pixels[index + 2]
                + transform[1, 1] * pixels[index + 1]
                + transform[1, 2] * pixels[index]
                + offsets[1];
            double blue = transform[2, 0] * pixels[index + 2]
                + transform[2, 1] * pixels[index + 1]
                + transform[2, 2] * pixels[index]
                + offsets[2];

            output[index + 2] = ToByte(red, round);
            output[index + 1] = ToByte(green, round);
            output[index] = ToByte(blue, round);
        }
        return output;
    }

    private static EigenDecomposition JacobiEigenDecomposition(double[,] source)
    {
        double[,] matrix = (double[,])source.Clone();
        double[,] vectors =
        {
            { 1.0, 0.0, 0.0 },
            { 0.0, 1.0, 0.0 },
            { 0.0, 0.0, 1.0 }
        };

        for (int iteration = 0; iteration < 64; iteration++)
        {
            int p = 0;
            int q = 1;
            double largest = Math.Abs(matrix[0, 1]);
            if (Math.Abs(matrix[0, 2]) > largest)
            {
                p = 0;
                q = 2;
                largest = Math.Abs(matrix[0, 2]);
            }
            if (Math.Abs(matrix[1, 2]) > largest)
            {
                p = 1;
                q = 2;
                largest = Math.Abs(matrix[1, 2]);
            }
            if (largest < 1e-12)
                break;

            double app = matrix[p, p];
            double aqq = matrix[q, q];
            double apq = matrix[p, q];
            double tau = (aqq - app) / (2.0 * apq);
            double tangent = tau >= 0.0
                ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
            double cosine = 1.0 / Math.Sqrt(1.0 + tangent * tangent);
            double sine = tangent * cosine;

            matrix[p, p] = app - tangent * apq;
            matrix[q, q] = aqq + tangent * apq;
            matrix[p, q] = 0.0;
            matrix[q, p] = 0.0;

            for (int k = 0; k < 3; k++)
            {
                if (k == p || k == q)
                    continue;

                double akp = matrix[k, p];
                double akq = matrix[k, q];
                matrix[k, p] = cosine * akp - sine * akq;
                matrix[p, k] = matrix[k, p];
                matrix[k, q] = sine * akp + cosine * akq;
                matrix[q, k] = matrix[k, q];
            }

            for (int k = 0; k < 3; k++)
            {
                double vkp = vectors[k, p];
                double vkq = vectors[k, q];
                vectors[k, p] = cosine * vkp - sine * vkq;
                vectors[k, q] = sine * vkp + cosine * vkq;
            }
        }

        int[] order = { 0, 1, 2 };
        Array.Sort(order, (left, right) => matrix[right, right].CompareTo(matrix[left, left]));
        double[] values = order.Select(index => matrix[index, index]).ToArray();
        double[,] sortedVectors = new double[3, 3];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
                sortedVectors[row, column] = vectors[row, order[column]];
        }

        return new EigenDecomposition(values, sortedVectors);
    }

    private static byte ToByte(double value, bool round)
    {
        int integer = round ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : (int)value;
        return (byte)Math.Clamp(integer, 0, 255);
    }

    private sealed record YxxColorSpace(
        string Name,
        double YMultiplier,
        double UMultiplier,
        double VMultiplier);

    private sealed record ChannelStatistics(double[] Sums, double[,] Products, long SampleCount);

    private sealed record EigenDecomposition(double[] Values, double[,] Vectors);
}

public sealed record DStretchResult(
    byte[] Pixels,
    long SampleCount,
    double[] Eigenvalues,
    double[,] Transform);
