#pragma OPENCL EXTENSION cl_khr_fp64 : enable
#pragma OPENCL FP_CONTRACT OFF

// Mirror TriangleQuery's feature distances and separating axes in assembly mm.
#define TOL 1e-10
typedef double3 V;

inline double sq(V p) { return dot(p, p); }
inline double unit(double x) { return clamp(x, 0.0, 1.0); }
inline V edge(const V *a, int i) { return a[(i+1)%3] - a[i]; }
inline V normal(const V *a) { return cross(a[1]-a[0], a[2]-a[0]); }

inline V edges(V w, V u, V v)
{
    double a = sq(u), e = sq(v), f = dot(v,w);
    if (a == 0) return e == 0 ? w : w - v*unit(f/e);
    double c = dot(u,w);
    if (e == 0) return w + u*unit(-c/a);
    V n = cross(u,v);
    double b = dot(u,v), det = sq(n);
    double x = det > 0 ? unit(dot(cross(v,w),n)/det) : 0;
    double y = (b*x+f)/e;
    if (y < 0) { y = 0; x = unit(-c/a); }
    else if (y > 1) { y = 1; x = unit((b-c)/a); }
    return w + u*x - v*y;
}

inline int inside(const V *a, V p, V n)
{
    double margin = -1e-14 * sq(n);
    return dot(cross(a[1]-a[0],p-a[0]),n) >= margin &&
           dot(cross(a[2]-a[1],p-a[1]),n) >= margin &&
           dot(cross(a[0]-a[2],p-a[2]),n) >= margin;
}

inline int face(V p, V u, const V *a, V n, double orientation, V *best)
{
    double nn = sq(n);
    if (nn == 0) return 0;
    double d = dot(p-a[0],n), rate = dot(u,n);
    if (rate != 0)
    {
        double t = -d/rate;
        if (t >= 0 && t <= 1 && inside(a,p+u*t,n)) return 1;
    }
    if (d*d < sq(*best)*nn && inside(a,p,n)) *best = n * (orientation*d/nn);
    return 0;
}

inline V nearest(const V *a, const V *b)
{
    V na = normal(a), nb = normal(b), best = a[0]-b[0];
    for (int i=0; i<3; i++)
    {
        if (face(a[i],edge(a,i),b,nb,1,&best) ||
            face(b[i],edge(b,i),a,na,-1,&best)) return (V)(0);
        for (int j=0; j<3; j++)
        {
            V delta = edges(a[i]-b[j],edge(a,i),edge(b,j));
            if (sq(delta) < sq(best)) best = delta;
        }
    }
    return best;
}

inline int project(const V *a, const V *b, V d, V n, double radius, double *enter, double *end, double release)
{
    double norm = sqrt(sq(n));
    double a0 = dot(a[0],n), a1 = dot(a[1],n), a2 = dot(a[2],n);
    double b0 = dot(b[0],n), b1 = dot(b[1],n), b2 = dot(b[2],n);
    double lo = fmin(b0,fmin(b1,b2)) - fmax(a0,fmax(a1,a2));
    double hi = fmax(b0,fmax(b1,b2)) - fmin(a0,fmin(a1,a2));
    double speed = dot(d,n);
    if (release > 0 && fabs(speed) > 1e-10 * release * norm &&
        (speed > 0 ? hi : -lo) * release <= 1e-9 * fabs(speed)) return 0;
    lo -= radius*norm;
    hi += radius*norm;
    if (speed == 0) return lo <= 0 && hi >= 0;
    *enter = fmax(*enter, (speed < 0 ? hi : lo)/speed);
    *end = fmin(*end, (speed < 0 ? lo : hi)/speed);
    return *enter <= *end;
}

inline double sweep(const V *a, const V *b, V d, double clearance, double release)
{
    double enter = 0, end = 1, radius = clearance + TOL;
    V na = normal(a), nb = normal(b);
    if (!project(a,b,d,na,radius,&enter,&end,release) ||
        !project(a,b,d,nb,radius,&enter,&end,release)) return INFINITY;
    for (int i=0; i<3; i++)
    {
        if (!project(a,b,d,cross(edge(a,i),na),radius,&enter,&end,release) ||
            !project(a,b,d,cross(edge(b,i),nb),radius,&enter,&end,release)) return INFINITY;
        for (int j=0; j<3; j++)
            if (!project(a,b,d,cross(edge(a,i),edge(b,j)),radius,&enter,&end,release))
                return INFINITY;
    }
    if (clearance == 0 && sq(na)>0 && sq(nb)>0) return enter;
    for (int k=0; k<48; k++)
    {
        V shifted[3] = { a[0]+d*enter, a[1]+d*enter, a[2]+d*enter };
        V delta = nearest(shifted,b);
        int closeEnough = sq(delta) <= (radius+TOL)*(radius+TOL);
        if (closeEnough && sq(delta) <= (clearance+1e-14)*(clearance+1e-14)) return enter;
        double previous = enter;
        if (!project(a,b,d,delta,clearance,&enter,&end,0)) return closeEnough ? previous : INFINITY;
        if (!(enter > previous)) return closeEnough ? previous : NAN;
    }
    return NAN;
}

__kernel void triangle_pairs(__global const double *pairs, __global double *results,
                             double x, double y, double z, double clearance, double release)
{
    size_t i = get_global_id(0);
    __global const double *p = pairs + 18*i;
    V d = (V)(x,y,z), origin = vload3(3,p);
    V a[3], b[3];
    for (int j=0; j<3; j++)
    {
        a[j] = vload3(j,p)-origin;
        b[j] = vload3(j+3,p)-origin;
        if (clearance < 0) a[j] += d;
    }
    results[i] = clearance < 0 ? sq(nearest(a,b)) : sweep(a,b,d,clearance,release);
}
