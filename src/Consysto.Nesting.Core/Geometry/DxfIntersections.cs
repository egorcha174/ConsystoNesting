namespace Consysto.FlatPattern.Geometry;

internal static class DxfIntersections
{
    internal readonly record struct Collision(double X,double Y,bool Overlap=false);
    private readonly record struct P(double X,double Y);
    private static P Vec(P a,P b)=>new(b.X-a.X,b.Y-a.Y);
    private static double Dot(P a,P b)=>a.X*b.X+a.Y*b.Y;
    private static double Cross(P a,P b)=>a.X*b.Y-a.Y*b.X;
    private static double D(P a,P b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    private static double Norm(double degrees)=>(degrees%360+360)%360;

    internal static bool OnArc(DxfElement e,double angle,double tolDegrees)
    {
        if(e.Kind==ElementKind.Circle)return true;
        if(e.Kind!=ElementKind.Arc)return false;
        var delta=e.SweepDegrees>=0?Norm(angle-e.StartDegrees):Norm(e.StartDegrees-angle);
        return delta<=Math.Abs(e.SweepDegrees)+tolDegrees ||
            Math.Abs(delta-360)<=tolDegrees;
    }

    internal static IReadOnlyList<Collision> Find(DxfElement a,DxfElement b,double tol)
    {
        if(a.Kind==ElementKind.Line&&b.Kind==ElementKind.Line)
            return LineLine(a,b,tol);
        if(a.Kind==ElementKind.Line)
            return LineCircle(a,b,tol);
        if(b.Kind==ElementKind.Line)
            return LineCircle(b,a,tol);
        return CircleCircle(a,b,tol);
    }

    private static IReadOnlyList<Collision> LineLine(DxfElement a,DxfElement b,double tol)
    {
        var p=new P(a.X,a.Y);var q=new P(b.X,b.Y);
        var r=new P(a.X2-a.X,a.Y2-a.Y);
        var s=new P(b.X2-b.X,b.Y2-b.Y);
        double cross=Cross(r,s);
        double lr=Math.Sqrt(r.X*r.X+r.Y*r.Y),ls=Math.Sqrt(s.X*s.X+s.Y*s.Y);
        if(lr<tol||ls<tol)return Array.Empty<Collision>();
        var qp=Vec(p,q);
        if(Math.Abs(cross)<=tol*(lr+ls))
        {
            // Nearly parallel: only report overlap if segments share the same supporting line.
            if(Math.Abs(Cross(qp,r))>tol*lr)return Array.Empty<Collision>();
            var lenSq=Dot(r,r);
            double t0=Dot(qp,r)/lenSq;
            double t1=Dot(Vec(p,new P(b.X2,b.Y2)),r)/lenSq;
            double lo=Math.Max(0,Math.Min(t0,t1)), hi=Math.Min(1,Math.Max(t0,t1));
            if(hi<lo-tol/lr)return Array.Empty<Collision>();
            double mid=(lo+hi)/2;
            var pos=new P(p.X+mid*r.X,p.Y+mid*r.Y);
            return new[]{new Collision(pos.X,pos.Y,(hi-lo)*lr>tol)};
        }
        double t=Cross(qp,s)/cross,u=Cross(qp,r)/cross;
        var ta=tol/lr;var tb=tol/ls;
        if(t< -ta||t>1+ta||u< -tb||u>1+tb)return Array.Empty<Collision>();
        t=Math.Clamp(t,0,1);
        var at=new P(p.X+t*r.X,p.Y+t*r.Y);
        return new[]{new Collision(at.X,at.Y)};
    }

    private static IReadOnlyList<Collision> LineCircle(DxfElement line,DxfElement curve,double tol)
    {
        var a=new P(line.X,line.Y);
        var d=new P(line.X2-line.X,line.Y2-line.Y);
        double lenSq=Dot(d,d);
        if(lenSq<=tol*tol)return Array.Empty<Collision>();
        var f=new P(a.X-curve.X,a.Y-curve.Y);
        double B=2*Dot(f,d), C=Dot(f,f)-curve.Radius*curve.Radius;
        double disc=B*B-4*lenSq*C;
        if(disc< -tol*(Math.Abs(B)+4*lenSq))return Array.Empty<Collision>();
        if(disc<0)disc=0;
        double sq=Math.Sqrt(disc);
        var candidates=new[]{(-B-sq)/(2*lenSq),(-B+sq)/(2*lenSq)};
        var output=new List<Collision>();
        foreach(double t in candidates)
        {
            if(t< -tol/Math.Sqrt(lenSq)||t>1+tol/Math.Sqrt(lenSq))continue;
            double clamped=Math.Clamp(t,0,1);
            var p=new P(a.X+clamped*d.X,a.Y+clamped*d.Y);
            var angle=Math.Atan2(p.Y-curve.Y,p.X-curve.X)*180/Math.PI;
            if(!OnArc(curve,angle,tol/Math.Max(curve.Radius,1)*180/Math.PI))continue;
            if(output.Any(v=>D(new(v.X,v.Y),p)<=tol))continue;
            output.Add(new Collision(p.X,p.Y));
        }
        return output;
    }

    private static IReadOnlyList<Collision> CircleCircle(DxfElement a,DxfElement b,double tol)
    {
        var ca=new P(a.X,a.Y);var cb=new P(b.X,b.Y);
        double d=D(ca,cb),r1=a.Radius,r2=b.Radius;
        if(d<=tol && Math.Abs(r1-r2)<=tol)
        {
            if(a.Kind==ElementKind.Circle || b.Kind==ElementKind.Circle ||
               CoaxialArcsOverlap(a,b,tol))
                return new[]{new Collision(a.X,a.Y,Overlap:true)};
            return Array.Empty<Collision>();
        }
        if(d<tol || d>r1+r2+tol || d<Math.Abs(r1-r2)-tol)return Array.Empty<Collision>();
        double x=(r1*r1-r2*r2+d*d)/(2*d);
        double h2=r1*r1-x*x;
        if(h2< -tol*Math.Max(r1,r2))return Array.Empty<Collision>();
        double h=Math.Sqrt(Math.Max(0,h2));
        double mx=ca.X+x*(cb.X-ca.X)/d,my=ca.Y+x*(cb.Y-ca.Y)/d;
        double rx=-(cb.Y-ca.Y)/d*h,ry=(cb.X-ca.X)/d*h;
        var output=new List<Collision>();
        foreach(var p in new[]{new P(mx+rx,my+ry),new P(mx-rx,my-ry)})
        {
            double aAngle=Math.Atan2(p.Y-ca.Y,p.X-ca.X)*180/Math.PI;
            double bAngle=Math.Atan2(p.Y-cb.Y,p.X-cb.X)*180/Math.PI;
            if(!OnArc(a,aAngle,tol/Math.Max(r1,1)*180/Math.PI) ||
               !OnArc(b,bAngle,tol/Math.Max(r2,1)*180/Math.PI))continue;
            if(output.Any(v=>D(new(v.X,v.Y),p)<=tol))continue;
            output.Add(new Collision(p.X,p.Y));
        }
        return output;
    }

    private static bool CoaxialArcsOverlap(DxfElement a,DxfElement b,double tol)
    {
        if(a.Kind!=ElementKind.Arc||b.Kind!=ElementKind.Arc)return true;
        if(Math.Abs(a.SweepDegrees)>=360 || Math.Abs(b.SweepDegrees)>=360)return true;
        var ar=Intervals(a);
        var br=Intervals(b);
        double minAngle=tol/Math.Max(a.Radius,1)*180/Math.PI;
        return ar.Any(x=>br.Any(y=>Math.Min(x.End,y.End)-Math.Max(x.Start,y.Start)>minAngle));
    }

    private static List<(double Start,double End)> Intervals(DxfElement e)
    {
        double start=Norm(e.SweepDegrees>=0?e.StartDegrees:e.StartDegrees+e.SweepDegrees);
        double end=start+Math.Abs(e.SweepDegrees);
        if(end<=360)return new(){(start,end)};
        return new(){(start,360),(0,end-360)};
    }
}
