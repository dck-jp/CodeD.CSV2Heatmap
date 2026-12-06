namespace CodeD.CSV2Heatmap.Gallery;

/// <summary>
/// Deterministic stand-ins for the kinds of grids this library is aimed at.
/// Values are synthetic; the pictures are only there to show color mapping.
/// </summary>
internal static class SyntheticSurfaces
{
    public static double[,] AfmTopography(int width, int height)
    {
        var data = new double[width, height];
        for (int y = 0; y < height; y++)
        {
            double ny = y / (height - 1.0);
            for (int x = 0; x < width; x++)
            {
                double nx = x / (width - 1.0);
                // Few wide terraces so each monolayer is a clear color band.
                const double step = 1.0;
                double field = AfmField(nx, ny);
                field += (Noise(x, y) - 0.5) * 0.18;
                double z = Math.Floor(field / step) * step;

                if (Bump(nx, ny, 0.33, 0.42, 0.10, 0.075) > 0.50)
                    z += step;
                if (Bump(nx, ny, 0.64, 0.66, 0.08, 0.055) > 0.58)
                    z -= step;

                double across = Math.Abs((ny - 0.18) - 0.55 * (nx - 0.08));
                if (nx > 0.08 && nx < 0.82 && across < 0.012)
                    z -= (1.0 - across / 0.012) * 1.6;

                z += 2.2 * Bump(nx, ny, 0.76, 0.30, 0.030, 0.030);
                z += 1.3 * Bump(nx, ny, 0.82, 0.38, 0.016, 0.016);
                z += 1.1 * Bump(nx, ny, 0.18, 0.76, 0.022, 0.022);

                z += (Noise(x * 3 + 11, y * 5 + 7) - 0.5) * 0.04;
                data[x, y] = z;
            }
        }

        return data;
    }

    public static double[,] ProfilometerHeight(int width, int height)
    {
        var data = new double[width, height];
        for (int y = 0; y < height; y++)
        {
            double ny = y / (height - 1.0);
            for (int x = 0; x < width; x++)
            {
                double nx = x / (width - 1.0);
                double crown = 16.0 * (1.0 - Math.Pow(ny * 2.0 - 1.0, 2.0));
                double wave = 2.4 * Math.Sin(nx * Math.PI * 3.0) + 1.1 * Math.Cos(ny * Math.PI * 2.2);
                // Grinding lay: ridges running along X.
                double lay = 0.85 * Math.Sin(ny * Math.PI * 46.0) + 0.18 * Math.Sin(nx * Math.PI * 70.0);
                double gy = ny - 0.57 - 0.035 * Math.Sin(nx * Math.PI * 2.0);
                double groove = -8.0 * Math.Exp(-(gy * gy) / (2.0 * 0.048 * 0.048));
                double pits = -2.6 * Bump(nx, ny, 0.18, 0.32, 0.035, 0.06)
                              - 1.8 * Bump(nx, ny, 0.78, 0.40, 0.028, 0.045);
                double rough = (Noise(x, y) - 0.5) * 0.45;
                data[x, y] = crown + wave + lay + groove + pits + rough;
            }
        }

        return data;
    }

    public static double[,] XyzHeight(int width, int height)
    {
        var data = new double[width, height];
        for (int y = 0; y < height; y++)
        {
            double ny = y / (height - 1.0);
            for (int x = 0; x < width; x++)
            {
                double nx = x / (width - 1.0);
                double z = 0.35 * nx - 0.12 * ny;
                z += (Noise(x, y) - 0.5) * 0.12;
                z += SphericalCap(nx, ny, 0.46, 0.50, 0.20, 36.0);
                z += SphericalCap(nx, ny, 0.73, 0.30, 0.065, 7.5);
                z += SphericalCap(nx, ny, 0.28, 0.72, 0.048, 4.5);
                z += SphericalCap(nx, ny, 0.70, 0.70, 0.032, 2.4);
                data[x, y] = z;
            }
        }

        return data;
    }

    public static double[,] FocusedIntensity(int width, int height)
    {
        var data = new double[width, height];
        for (int y = 0; y < height; y++)
        {
            double ny = (y + 0.5) / height - 0.5;
            for (int x = 0; x < width; x++)
            {
                double nx = (x + 0.5) / width - 0.5;
                double r = Math.Sqrt(nx * nx + ny * ny);
                double core = 2.0e5 * Math.Exp(-(r * r) / (2.0 * 0.026 * 0.026));
                double kr = r * 68.0;
                double ring = kr < 1e-4 ? 0.0 : 4200.0 * Math.Pow(Math.Sin(kr) / kr, 2.0) * Math.Exp(-r * 1.4);
                double satellite =
                    11000.0 * Math.Exp(-((nx - 0.13) * (nx - 0.13) + (ny + 0.07) * (ny + 0.07)) / (2.0 * 0.012 * 0.012))
                    + 6500.0 * Math.Exp(-((nx + 0.15) * (nx + 0.15) + (ny - 0.11) * (ny - 0.11)) / (2.0 * 0.010 * 0.010));
                double background = 25.0 + 10.0 * Noise(x, y);
                data[x, y] = core + ring + satellite + background;
            }
        }

        return data;
    }

    private static double AfmField(double nx, double ny)
    {
        double z = 0;
        z += 2.4 * Math.Sin(nx * Math.PI * 1.7 + 0.4);
        z += 1.7 * Math.Sin(ny * Math.PI * 1.35 + 0.9);
        z += 0.9 * Math.Sin((nx * 1.1 + ny) * Math.PI);
        z += 0.7 * nx;
        return z;
    }

    private static double Bump(double nx, double ny, double cx, double cy, double sx, double sy)
    {
        double dx = (nx - cx) / sx;
        double dy = (ny - cy) / sy;
        return Math.Exp(-0.5 * (dx * dx + dy * dy));
    }

    private static double SphericalCap(double nx, double ny, double cx, double cy, double radius, double heightScale)
    {
        double dx = nx - cx;
        double dy = ny - cy;
        double r2 = dx * dx + dy * dy;
        double limit = radius * radius;
        if (r2 >= limit)
            return 0;
        return heightScale * Math.Sqrt(limit - r2);
    }

    private static double Noise(int x, int y)
    {
        uint n = (uint)(x * 374761393 + y * 668265263);
        n = (n ^ (n >> 13)) * 1274126177u;
        n ^= n >> 16;
        return (n & 0xFFFFFF) / 16777215.0;
    }
}
