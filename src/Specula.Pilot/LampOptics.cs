namespace Specula.Instruments;

// Shared by INITIUM and Precision. All coordinates are in the native L6 plane.
// The white spot in the former open plate is baked into the base as well as
// the additive layers. Only the closed steel and exterior reflection are used.
internal sealed class LampOptics
{
    const int N=384, X=192, Y=219, Radius=109;
    const double Edge=220, PinX=130, PinY=-40;
    static readonly double[] Seams=[-6,39,86,135,176,219,263,309];
    readonly byte[][] leaf=new byte[8][];
    readonly byte[] closed,reflection;
    internal double Position {get; private set;}
    internal int ExposedPixels {get; private set;}
    // Each blade has a concave cutting edge. Its centre is D from the
    // spindle. Integrate the limiting arc over one eighth of the opening,
    // including the fixed circular seat when the corners reach it.
    static double OpenArea(double rise)
    {
        const double half=Math.PI/8;
        double d=Edge-Radius*rise, s=Math.Sin(half);
        double corner=Math.Sqrt(Edge*Edge-d*d*s*s)-d*Math.Cos(half);
        double y=corner*s, seat=0;
        if(corner>Radius)
        {
            double x=Math.Min(Radius,(Edge*Edge-d*d-Radius*Radius)/(2*d));
            y=Math.Sqrt(Radius*Radius-x*x);
            seat=Radius*Radius*(half-Math.Acos(x/Radius));
        }
        return 8*(Edge*Edge*Math.Asin(y/Edge)-d*y+seat);
    }

    internal static double PositionForArea(double p)
    {
        if(!(p>=0 && p<=1)) throw new ArgumentOutOfRangeException(nameof(p));
        if(p==0 || p==1)return p;
        // Calibrate in native pixel centres, including the fractional seat
        // area continuously over the last half percent of travel.
        const int pixels=37285;
        double target=pixels*p+(Math.PI*Radius*Radius-pixels)*Math.Max(0,200*p-199);
        double lo=0,hi=1;
        for(int i=0;i<28;i++)
        {
            double mid=(lo+hi)/2;
            if(OpenArea(mid)<target)lo=mid;else hi=mid;
        }
        return (lo+hi)/2;
    }

    internal LampOptics(byte[] steel,byte[] bounce)
    {
        closed=steel;
        reflection=bounce;
        // Prepare the back overlap once in leaf coordinates. Rigid transforms
        // can expose a narrow strip hidden under the next leaf in the master.
        // Extend that leaf's own dark edge texels, never sample its neighbour.
        for(int k=0;k<8;k++)
        {
            double axis=Seams[k]*Math.PI/180, span=((Seams[(k+1)%8]-Seams[k]+360)%360)*Math.PI/180;
            double ca=Math.Cos(axis), sa=Math.Sin(axis);
            var map=leaf[k]=new byte[256*256];
            for(int y=0;y<256;y++)
            for(int x=0;x<256;x++)
            {
                // The hidden heel crosses the master's central seam during
                // rotation. Fold it back inside this leaf without an angle wrap.
                double u=Math.Sqrt((x-128)*(x-128)+16*16),v=y-128,distance=Math.Sqrt(u*u+v*v);
                // Remap the original steel (83 px arc) to the new blank once.
                double r=Math.Min(distance,106),start=Math.Asin(r/(2*83));
                double arc=Math.Atan2(v,u)+Math.Asin(distance/(2*Edge));
                if(arc>span*.82)arc=Math.Max(.07,1.64*span-arc);
                arc=Math.Clamp(arc,.075+2/r,span-.075-2/r);
                double sx=r*Math.Cos(start+arc),sy=r*Math.Sin(start+arc);
                int p=4*((int)Math.Round(X+sx*ca-sy*sa)+N*(int)Math.Round(Y+sx*sa+sy*ca));
                map[y*256+x]=closed[p+1];
            }
        }
    }

    static double Angle(double p)
    {
        double target=Edge-Radius*p, lo=0, hi=1.1;
        for(int i=0;i<24;i++)
        {
            double a=(lo+hi)/2, c=Math.Cos(a),s=Math.Sin(a);
            double x=PinX*(1-c)-(Edge+PinY)*s, y=PinY-(Edge+PinY)*c+PinX*s;
            if(x*x+y*y>target*target)lo=a;else hi=a;
        }
        return (lo+hi)/2;
    }


    // Fixed curved glass over the opal. The reflection is a pair of curved
    // window panes in the upper left, independent of colour and blade pose.
    readonly record struct Glass(float Pass,float Window,float Ambient,float Rim);
    static readonly Glass[] Lens=MakeLens();
    static Glass[] MakeLens()
    {
        var plane=new Glass[N*N];
        static double Ramp(double x)=>Math.Clamp(x,0,1);
        for(int y=-Radius;y<=Radius;y++)
        for(int x=-Radius;x<=Radius;x++)
        {
            double u=x/(double)Radius,v=y/(double)Radius,r=Math.Sqrt(u*u+v*v);
            if(r>=1)continue;
            // Broad attenuation through the shoulder and the overhanging hood.
            // Profile fitted to the upper/lower meridians of references 05/06.
            double pass=Ramp(1-.080*r*r-.145*Math.Pow(r,4)-.17*Math.Pow(r,8)
                -.59*Math.Pow(r,22)+v*(.075*r+.08*r*r)+.045*v);
            double a=Math.Atan2(-u,-v);
            double rho=r+.035*(a-.6)*(a-.6);
            double pane=Ramp((rho-.493)*95)*Ramp((.712-rho)*95)*
                Ramp((a-.115)*71)*Ramp((1.04-a)*71)*Ramp((Math.Abs(a-.609)-.022)*76);
            double sky=pane*(.42+.26*Math.Exp(-24*(a-.81)*(a-.81))+.07*(rho-.56)/.2);
            double ambient=17+44*Math.Exp(-2.7*((u+.36)*(u+.36)+(v+.47)*(v+.47)))+
                13*Math.Exp(-32*(v+.38*u-.57)*(v+.38*u-.57));
            double rim=Math.Exp(-Math.Pow((r-.978)*88,2))*(.12+.09*v);
            plane[(y+Y)*N+x+X]=new((float)pass,(float)sky,(float)ambient,(float)rim);
        }
        return plane;
    }
    static byte Byte(double n)=>(byte)Math.Clamp(n+.5,0,255);

    // Input and output are straight BGRA. Alpha belongs to the housing.
    internal void Render(Span<byte> output,ReadOnlySpan<byte> bgr,double power,double fraction)
    {
        double position=Position=PositionForArea(fraction);
        ExposedPixels=0;
        double spill=power*(.18+.82*fraction);
        for(int i=0;i<closed.Length;i+=4)
        {
            if(closed[i+3]==0)continue;
            int lo=Math.Min(reflection[i],Math.Min(reflection[i+1],reflection[i+2]));
            int hi=Math.Max(reflection[i],Math.Max(reflection[i+1],reflection[i+2]));
            for(int j=0;j<3;j++)
                output[i+j]=Byte(closed[i+j]+spill*(lo+(hi-lo)*bgr[j]/255d));
            output[i+3]=closed[i+3];
        }
        var theta=Angle(position);
        var c=Math.Cos(theta); var s=Math.Sin(theta);
        var dx=PinX*(1-c)-(Edge+PinY)*s;
        var dy=PinY-(Edge+PinY)*c+PinX*s;
        Span<double> px=stackalloc double[8],py=stackalloc double[8],cos=stackalloc double[8],sin=stackalloc double[8];
        for(int k=0;k<8;k++)
        {
            double axis=(-7.5+45*k)*Math.PI/180;
            px[k]=dx*Math.Cos(axis)-dy*Math.Sin(axis);
            py[k]=dx*Math.Sin(axis)+dy*Math.Cos(axis);
            cos[k]=Math.Cos(theta-axis);sin[k]=Math.Sin(theta-axis);
        }

        for(int y=-Radius;y<=Radius;y++)
        for(int x=-Radius;x<=Radius;x++)
        {
            int rr=x*x+y*y;
            if(rr>=Radius*Radius)continue;
            int i=4*((y+Y)*N+x+X);
            int winner=-1;
            double edge=0,nearest=0;
            if(fraction<1)
            for(int k=0;k<8;k++)
            {
                double ax=x-px[k],ay=y-py[k],d=ax*ax+ay*ay;
                nearest=Math.Max(nearest,d);
                if(d<Edge*Edge)continue;
                int next=(k+1)&7;
                double bx=x-px[next],by=y-py[next];
                if(bx*bx+by*by>=Edge*Edge)continue;
                winner=k;edge=(d-Edge*Edge)/(2*Edge);
                break;
            }
            if(fraction==0 && rr==0)continue;
            if(winner<0)
            {
                ExposedPixels++;
                Glass lens=Lens[i/4];
                // Broad penumbra cast by the nearest opaque leaf. Fade it
                // out at the fixed seat to keep the last frame continuous.
                double gap=Edge-Math.Sqrt(nearest);
                double shade=1-(.68-.20*y/Radius)*Math.Clamp((1-position)*12,0,1)*Math.Exp(-gap/13);
                double transmit=power*lens.Pass*shade;
                double reflected=lens.Window*(.62+.38*power)*(.70+.30*shade);
                for(int j=0;j<3;j++)
                {
                    double opal=bgr[j]*transmit;
                    if(bgr[j] is > 60 and < 230) opal*=.80+.20*lens.Pass*shade;
                    double dark=(1-power)*(lens.Ambient+(1-j)*2)*shade;
                    double border=lens.Rim*(40+power*bgr[j]);
                    output[i+j]=Byte((dark+opal+border)*(1-reflected)+reflected*244);
                }
                continue;
            }

            // Inverse pivot rotation. No scaling, interpolation of leaf shapes
            // or cross-dissolve between the seven poses.
            int b=winner;
            double tx=x-px[b],ty=y-py[b];
            double u=128+tx*cos[b]-ty*sin[b],v=128-Edge+tx*sin[b]+ty*cos[b];
            int a=(int)u, row=(int)v;
            if(a is <0 or >254 || row is <0 or >254)throw new InvalidOperationException("L6 texture extent");
            var tex=leaf[b];
            double fx=u-a,fy=v-row;
            int pos=row*256+a;
            double luma=(tex[pos]*(1-fx)+tex[pos+1]*fx)*(1-fy)+(tex[pos+256]*(1-fx)+tex[pos+257]*fx)*fy;

            // Occlusion is binary. Only reflected light reaches the steel.
            // Integrate the bevel across a pixel to avoid a one-pixel
            // strobe along the moving contour. The leaf stays opaque.
            double rim=Math.Clamp(1-edge/2.5,0,1)*Math.Min(1,edge+.44);
            double shine=spill*(130*rim+68/(1+edge*.22));
            double seat=Math.Clamp((Radius-Math.Sqrt(rr))/12,.42,1);
            for(int j=0;j<3;j++)
                output[i+j]=Byte((luma*(1+.035*(j-1))+41*rim+shine*bgr[j]/255d)*seat);
        }
    }
}
