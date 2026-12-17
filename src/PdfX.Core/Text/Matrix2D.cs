namespace PdfX.Core.Text;

/// <summary>
/// 2D affine transformation matrix in PDF row-vector form:
/// [ A  B  0 ]
/// [ C  D  0 ]
/// [ E  F  1 ]
/// </summary>
public readonly record struct Matrix2D(double A, double B, double C, double D, double E, double F)
{
    public static readonly Matrix2D Identity = new(1, 0, 0, 1, 0, 0);

    public static Matrix2D CreateTranslation(double tx, double ty) => new(1, 0, 0, 1, tx, ty);

    public static Matrix2D CreateScale(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    /// <summary>
    /// Row-vector matrix multiplication: <c>this * other</c>.
    /// Transforming a point p by <c>m1.Multiply(m2)</c> applies <c>m1</c> first, then <c>m2</c>.
    /// </summary>
    public Matrix2D Multiply(Matrix2D other) => new(
        A * other.A + B * other.C,
        A * other.B + B * other.D,
        C * other.A + D * other.C,
        C * other.B + D * other.D,
        E * other.A + F * other.C + other.E,
        E * other.B + F * other.D + other.F);

    public (double X, double Y) TransformPoint(double x, double y) =>
        (A * x + C * y + E, B * x + D * y + F);

    /// <summary>
    /// Transforms an axis-aligned rectangle through this matrix and returns the enclosing
    /// axis-aligned bounding box (X, Y, Width, Height).
    /// </summary>
    public (double X, double Y, double Width, double Height) TransformRect(double x, double y, double width, double height)
    {
        var p0 = TransformPoint(x, y);
        var p1 = TransformPoint(x + width, y);
        var p2 = TransformPoint(x, y + height);
        var p3 = TransformPoint(x + width, y + height);

        double minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
        double maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
        double minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
        double maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));

        return (minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>
    /// Effective vertical scale factor (length of transformed unit Y vector).
    /// </summary>
    public double VerticalScale => Math.Sqrt(C * C + D * D);

    /// <summary>
    /// Effective horizontal scale factor (length of transformed unit X vector).
    /// </summary>
    public double HorizontalScale => Math.Sqrt(A * A + B * B);

    public static Matrix2D FromArray(double[]? values)
    {
        if (values is null || values.Length < 6)
            return Identity;
        return new Matrix2D(values[0], values[1], values[2], values[3], values[4], values[5]);
    }
}
