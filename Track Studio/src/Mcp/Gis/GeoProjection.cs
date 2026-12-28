using System;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// The coordinate systems of the geodata services: UTM on ETRS89 (EPSG 25828-25838) or WGS84 (326xx, 327xx), Web Mercator (3857) and degrees (4326).
    /// ETRS89 and WGS84 are taken as equal; they differ by less than a metre.
    /// </summary>
    public static class GeoProjection
    {
        const double A = 6378137.0, F = 1 / 298.257222101, K0 = 0.9996;

        static bool Utm(int epsg, out int zone, out bool south)
        {
            zone = 0;
            south = false;
            if (epsg >= 25828 && epsg <= 25838) zone = epsg - 25800;
            else if (epsg >= 32601 && epsg <= 32660) zone = epsg - 32600;
            else if (epsg >= 32701 && epsg <= 32760) { zone = epsg - 32700; south = true; }
            return zone > 0;
        }

        public static void Forward(int epsg, double lat, double lon, out double x, out double y)
        {
            double p = lat * Math.PI / 180;
            if (epsg == 4326)
            {
                x = lon;
                y = lat;
                return;
            }
            if (epsg == 3857)
            {
                x = A * lon * Math.PI / 180;
                y = A * Math.Log(Math.Tan(Math.PI / 4 + p / 2));
                return;
            }
            if (!Utm(epsg, out int zone, out bool south))
                throw new McpException($"The coordinate system EPSG:{epsg} is not known here. Known: UTM (258xx, 326xx, 327xx), 3857, 4326.");

            //The series of Krüger.
            double n = F / (2 - F), n2 = n * n, n3 = n2 * n;
            double a = A / (1 + n) * (1 + n2 / 4 + n2 * n2 / 64);
            double[] alpha = { n / 2 - 2 * n2 / 3 + 5 * n3 / 16, 13 * n2 / 48 - 3 * n3 / 5, 61 * n3 / 240 };
            double e = 2 * Math.Sqrt(n) / (1 + n);
            double t = Math.Sinh(Atanh(Math.Sin(p)) - e * Atanh(e * Math.Sin(p)));
            double dl = (lon - (zone * 6 - 183)) * Math.PI / 180;
            double xi = Math.Atan2(t, Math.Cos(dl)), eta = Atanh(Math.Sin(dl) / Math.Sqrt(1 + t * t));
            double u = eta, v = xi;
            for (int j = 1; j <= 3; j++)
            {
                u += alpha[j - 1] * Math.Cos(2 * j * xi) * Math.Sinh(2 * j * eta);
                v += alpha[j - 1] * Math.Sin(2 * j * xi) * Math.Cosh(2 * j * eta);
            }
            x = 500000 + K0 * a * u;
            y = (south ? 10000000 : 0) + K0 * a * v;
        }

        public static void Inverse(int epsg, double x, double y, out double lat, out double lon)
        {
            if (epsg == 4326)
            {
                lat = y;
                lon = x;
                return;
            }
            if (epsg == 3857)
            {
                lon = x / A * 180 / Math.PI;
                lat = (2 * Math.Atan(Math.Exp(y / A)) - Math.PI / 2) * 180 / Math.PI;
                return;
            }
            if (!Utm(epsg, out int zone, out bool south))
                throw new McpException($"The coordinate system EPSG:{epsg} is not known here.");

            double n = F / (2 - F), n2 = n * n, n3 = n2 * n;
            double a = A / (1 + n) * (1 + n2 / 4 + n2 * n2 / 64);
            double[] beta = { n / 2 - 2 * n2 / 3 + 37 * n3 / 96, n2 / 48 + n3 / 15, 17 * n3 / 480 };
            double[] delta = { 2 * n - 2 * n2 / 3 - 2 * n3, 7 * n2 / 3 - 8 * n3 / 5, 56 * n3 / 15 };
            double xi = (y - (south ? 10000000 : 0)) / (K0 * a), eta = (x - 500000) / (K0 * a);
            double u = eta, v = xi;
            for (int j = 1; j <= 3; j++)
            {
                v -= beta[j - 1] * Math.Sin(2 * j * xi) * Math.Cosh(2 * j * eta);
                u -= beta[j - 1] * Math.Cos(2 * j * xi) * Math.Sinh(2 * j * eta);
            }
            double chi = Math.Asin(Math.Sin(v) / Math.Cosh(u));
            double phi = chi;
            for (int j = 1; j <= 3; j++)
                phi += delta[j - 1] * Math.Sin(2 * j * chi);
            lat = phi * 180 / Math.PI;
            lon = zone * 6 - 183 + Math.Atan2(Math.Sinh(u), Math.Cos(v)) * 180 / Math.PI;
        }

        static double Atanh(double value) => 0.5 * Math.Log((1 + value) / (1 - value));
    }
}
