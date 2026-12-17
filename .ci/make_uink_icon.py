from PIL import Image, ImageDraw, ImageFont
S=4; W=256*S
img=Image.new('RGBA',(W,W),(0,0,0,0))
d=ImageDraw.Draw(img)
blue=(30,115,245,255); white=(255,255,255,255); gray=(128,128,128,255)
sc=lambda x:int(round(x*S))
l,t,r,b=44,8,212,248
d.rounded_rectangle([sc(l),sc(t),sc(r),sc(b)], radius=sc(16), fill=white, outline=blue, width=sc(7))
fold=54
d.polygon([(sc(r-fold+4),sc(t+7)),(sc(r-7),sc(t+fold-4)),(sc(r-7),sc(t+7))], fill=white)
d.line([(sc(r-fold),sc(t)),(sc(r-fold),sc(t+fold)),(sc(r),sc(t+fold))], fill=blue, width=sc(7), joint='curve')
font_path='/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf'
size=76
while size>30:
    f=ImageFont.truetype(font_path, size*S)
    bbox=d.textbbox((0,0),'uink',font=f)
    if bbox[2]-bbox[0] <= sc(134): break
    size-=2
bbox=d.textbbox((0,0),'uink',font=f)
tw,th=bbox[2]-bbox[0],bbox[3]-bbox[1]
x=(W-tw)//2-bbox[0]; y=sc(82)-(th//2)-bbox[1]
d.text((x,y),'uink',font=f,fill=blue)
for yy in (168,192,216):
    d.rounded_rectangle([sc(60),sc(yy),sc(196),sc(yy+4)], radius=sc(2), fill=gray)
out=img.resize((256,256),Image.LANCZOS)
out.save('SCHOOL_PDF/Resources/uink.ico', format='ICO', sizes=[(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)])
