# The winter mountain station under the Windows client's main page: original pixel art, drawn here.
# Run from the repository root (needs Pillow): python assets/alpine.py
# Writes clients/windows/Station.bin (a 256-colour palette, then 320 frames of 400 x 80 as gzip blocks of
# palette indices) and previews in artifacts/. The seed is fixed, so the palette and the frames come out the
# same every time; another zlib may only compress them differently.
from PIL import Image,ImageDraw,ImageFilter,ImageEnhance
from math import sin,cos,pi
import random,struct,gzip
from pathlib import Path
W,H=400,80
rng=random.Random(35)
R=rng.randint
def canvas(im):
 global d
 d=ImageDraw.Draw(im)
def r(x,y,w,h,c):d.rectangle((x,y+12,x+w-1,y+h+11),'#'+c)
def l(x,y,u,v,c):d.line((x,y+12,u,v+12),'#'+c)
def poly(p,c):d.polygon([(x,y+12) for x,y in p],'#'+c)
def dot(x,y,rad,c):d.ellipse((x-rad,y+12-rad,x+rad,y+12+rad),'#'+c)
ink='101e39';blue='233e64';ice='a9d9f6';snow='ecfaff';mint='3aeadf';light='ffe8ab';orange='ff9750'
bg=Image.new('RGB',(W,H));canvas(bg)
for y,c in enumerate('111c3d 162449 1d305b 263b6a 304877 40588b 536998 747ca5 988eb4 c49bb3 f5b7a3'.split()):r(0,y*4-12,400,80,c)
for _ in range(62):r(R(0,399),R(-12,17),1,1,rng.choice([ice,'637fac','486496']))
dot(155,11,4,'ffedbf');dot(157,10,3,'536998')
for x,y in [(89,6),(185,8),(249,0),(27,4),(367,8)]:
 r(x,y,1,3,ice);r(x-1,y+1,3,1,snow)
for _ in range(25):
 x=R(0,399);y=R(17,27);r(x,y,R(5,34),1,'b1a1c1')
for x,y,a in [(22,9,39),(100,12,48),(128,18,27),(220,10,35),(184,16,30),(355,8,52),(277,10,38),(56,17,33)]:
 poly([(x-a,39),(x,y),(x+a,39)],'344c79')
 poly([(x,y),(x-a,39),(x-9,31),(x-4,y+6),(x+1,y+8)],'728cb7')
 poly([(x,y),(x-12,y+10),(x-4,y+6),(x-3,y+8),(x+1,y+4),(x+9,y+8)],'b4cfee')
for x in range(0,400,2):
 h=R(1,6)+int(4*sin(x/18))
 r(x,32-h,2,20,'284267')
for x in list(range(44,132,15))+list(range(175,252,16))+[148,162,370]:
 y=R(30,35)
 r(x,y,12,10,blue);r(x+1,y,10,8,'46567b')
 r(x+8,y-5,2,6,blue)
 poly([(x-2,y),(x+5,y-5),(x+13,y)],ink)
 l(x-2,y-1,x+5,y-6,ice);l(x+5,y-6,x+13,y-1,ice)
 for dx in (2,7):r(x+dx,y+1,2,3,rng.choice([orange,light,'e3b8a3']))
def tree(x,y,h):
 r(x-1,y-h,2,h,ink)
 for i in range(4):
  t=y-h+i*h//5; a=int(h*(.09+i*.048))
  for j in range(a+2):
   w=j+int(j>2)
   r(x-w,t+j,2*w+1,1,ink if j>=a else '1b3954')
   if j<a:
    r(x-w,t+j,max(1,int(w*1.3)),1,'588ab1')
    r(x-w,t+j,max(1,w//2),1,ice)
    if j%3==0:r(x+w-1,t+j,2,1,'7eabcd')
for x in range(0,400,9):
 if x<41 or 115<x<140 or 244<x<400:tree(x,41,R(11,25))
r(0,42,W,17,'304b70')
for a in range(-28,400,104):
 for j in range(104):
  y=16+round(4*sin(pi*j/104));r(a+j,y,1,1,'253753')
  if j%20==0:r(a+j,y,1,23-y,'35476a')
 r(a,13,2,38,blue);r(a-5,15,14,2,ink);l(a,22,a+6,16,ink)
r(0,23,400,1,'344262')
r(0,49,W,2,ink);r(0,49,W,1,ice)
fg=Image.new('RGBA',bg.size);canvas(fg)
r(0,51,W,17,'839dc8');r(0,51,W,2,'d5effa');r(0,54,W,1,'56759b')
for x in range(0,W,9):r(x,53,6,1,'f7c882')
for i in range(195):
 r(R(0,W),R(55,67),R(1,7),1,rng.choice(['6486b2','a3c1e0','8cadd1']))
for x in range(0,W,11):
 y=R(63,67);r(x,y,18,6,ice);r(x+3,y-1,12,1,snow)
for x,h in [(1,54),(15,36),(33,21),(390,50),(373,29),(399,41)]:tree(x,60,h)
for x in [42,223,362]:
 r(x,19,2,40,ink);r(x-1,55,4,5,ink);r(x-2,58,6,2,blue)
 r(x-3,15,8,7,ink);r(x-2,16,6,5,orange);r(x-1,16,4,4,'fff8ce')
 r(x-4,14,10,2,ink);r(x-3,13,8,1,ice);r(x,11,2,2,ink)
 for j in range(3):r(x-9+j*4,56+j,12,1,'edd0ac')
# shelter
r(258,25,82,32,blue)
for x in [260,286,312]:
 r(x,28,24,27,'3c5e82')
 for i in range(5):l(x+2+i,43,x+14+i,29,'50779a')
 r(x,29,24,2,'b18577');r(x,46,24,1,'69819a')
for x in [256,283,309,337]:
 r(x,24,3,36,ink);r(x,27,1,30,'7193ab')
r(249,21,98,6,ink);r(250,20,96,2,ice);r(253,19,91,2,snow)
for x in [263,314]:r(x,27,18,1,light)
r(271,7,55,14,ink);r(272,8,53,11,'142f47');r(271,7,55,1,'87a6c2')
letters={
 'N':[17,25,25,21,19,19,17],
 'E':[31,16,16,30,16,16,31],
 'T':[31,4,4,4,4,4,4],
 'L':[16,16,16,16,16,16,31],
 'A':[14,17,17,31,17,17,17]}
for k,c in enumerate('NETLANE'):
 for j,v in enumerate(letters[c]):
  for i in range(5):
   if v&(16>>i):r(275+k*7+i,j+10,1,1,'a5d6dd')
r(269,47,41,6,ink);r(268,51,43,2,'d78554');r(269,47,41,1,'bf8059')
for x in [271,306]:r(x,53,2,6,ink)
r(317,33,13,16,ink);r(318,34,11,14,ice)
for i in range(4):r(319,36+i*3,8,1,blue)
# traveller with satchel
r(279,50,11,3,ink);r(286,52,3,6,ink);r(281,52,3,6,blue)
for x in [280,285]:r(x,57,5,2,ink)
r(278,41,10,10,'9f422f');r(278,42,7,8,'ee7543');r(276,46,4,3,'ffbe70')
r(278,35,8,6,'ffd4a6');r(283,36,4,5,ink);r(279,37,1,2,ink)
r(277,34,10,2,mint);r(279,31,7,3,'2694a6');r(281,29,3,2,snow)
r(277,40,10,2,'56dace');r(293,53,7,6,'683d45');r(294,52,4,2,ink)
# sleeping ginger cat
r(325,55,8,4,'d36539');r(324,54,5,4,'ff9d51');r(324,53,1,1,orange);r(328,53,1,1,orange)
r(325,56,2,1,ink);r(327,58,4,1,light)
def glow(im,x,y,size,c,power):
 halo=Image.new('L',(size*2+1,)*2)
 halo.putdata([int(power*max(0,1-((i-size)**2+(j-size)**2)**.5/size)**2) for j in range(size*2+1) for i in range(size*2+1)])
 im.paste('#'+c,(x-size,y+12-size,x+size+1,y+13+size),halo)
flakes=[(R(0,399),R(0,79),R(1,3),R(0,50)) for _ in range(171)]
def render(t):
 im=bg.copy();canvas(im)
 def falls(front):
  for a,b,v,p in flakes:
   if front!=(v==3):continue
   x=(a+int(4*sin(p+2*pi*t/320))+t*5//4)%400 if v==3 else (a+int(5*sin(p+2*pi*t/320)))%400
   y=(b+t*v//4)%80-12
   if 272<=x<=324 and 9<=y-(12 if front else 0)<=17:continue
   r(x,y,1+int(p<5 and front),1,'e4ffff' if front else '8cacca')
 falls(False)
 nose=round(-14+4.15*(t-32))
 for car in range(4):
  x=nose-102*(car+1)
  if x>400 or x<-105:continue
  r(x,42,102,4,ink)
  for k in [12,17,82,87]:dot(x+k,47,2,ink)
  r(x+2,29,99,17,'93c6d6');r(x+3,28,95,1,snow);r(x+9,26,18,2,'47617b')
  r(x+2,31,99,10,'163753');r(x+2,42,99,3,'107b90');r(x+2,42,99,1,mint)
  for j in range(8):
   xx=x+6+j*11
   if j in [1,6]:
    r(xx,30,9,16,'47849c');r(xx+1,32,7,7,'ffd18a');r(xx+4,31,1,15,blue)
   else:
    r(xx,33,9,6,light);r(xx,37,9,2,'f7b978')
    if (j+car)%3:
     r(xx+4,35,2,2,'845567');r(xx+3,37,4,2,'674b63')
  if car==0:
   poly([(x+94,28),(x+99,29),(x+102,39),(x+102,45),(x+94,45)],'caf2f8')
   poly([(x+94,31),(x+99,31),(x+101,37),(x+94,37)],ink)
   r(x+99,40,4,2,'ffffcc'); glow(im,x+102,41,16,'ffcb7a',180)
  if car==3:r(x+2,40,3,2,'ff5846')
  if car in (1,3):
   l(x+55,27,x+47,25,ink);l(x+47,25,x+60,23,ink)
 im.paste(fg,(0,0),fg);canvas(im)
 for x in [42,223,362]:
  glow(im,x,18,22,'ff9840',int(128+9*sin(t*pi/40+x)))
  r(x-1,16,4,4,'fff5c5')
 for x in [271,322]:glow(im,x,27,14,'ffb661',95)
 for j in range(4):r(287+2*j,41+round(sin(t*pi/10+j)),2,2,'52dacc')
 for j in range(3):
  u=(t+7*j)%40
  if u<24:r(276-u//3,39-u//4,2,1,'aec4d3')
 r(332,57,3,1,orange);r(334,55+round(sin(t*pi/20)),1,3,orange)
 # Keep the lettering and faces intact at 2x. Shorten the roof,
 # posts, walls and platform by omitting selected pixel rows.
 compact=im.copy()
 rows=[y for y in range(6,64) if y not in (21,23,27,30,32,44,50,52)]
 for i,y in enumerate(rows):
  compact.paste(im.crop((0,y+12,W,y+13)),(0,30+i))
 canvas(compact)
 falls(True)
 return ImageEnhance.Color(compact).enhance(.90).point(lambda v:round(v*.84))
if __name__=='__main__':
 frames=[render((t+76)%320) for t in range(320)]
 pal=Image.new('RGB',(400,80*16))
 for j in range(16):pal.paste(frames[j*17],(0,j*80))
 pal=pal.quantize(256)
 colors=pal.getpalette()
 preview=[]
 with open('clients/windows/Station.bin','wb') as f:
  for j in range(0,768,3):f.write(bytes(colors[j:j+3][::-1]+[255]))
  for i,frame in enumerate(frames):
   pic=frame.quantize(palette=pal,dither=Image.Dither.NONE)
   block=gzip.compress(pic.tobytes(),6,mtime=0)
   f.write(struct.pack('<i',len(block))+block)
   if i in (0,76):pic.crop((29,30,371,80)).resize((1368,200),0).save('artifacts/scene%d.png'%i)

   preview.append(pic.crop((29,30,371,80)).resize((1368,200),0))
 preview[0].save('artifacts/Alpine.gif',save_all=True,append_images=preview[1:],duration=40,loop=0,optimize=False)
