"""Makes the message videos in Playback/Notices. Needs ffmpeg, Pillow, the Inter fonts and brotli.

Raise PlaybackNotices.Version after changing them, so servers unpack the new ones.
"""
import subprocess
from PIL import Image,ImageDraw,ImageFont
F='/usr/share/fonts/opentype/inter/Inter-%s.otf'
C={'down':("Emby isn’t responding","There’s nothing wrong with this title or your device.","Go back and try again in a few minutes."),
'login':("Emby Bridge needs signing in","The Emby server no longer accepts this server’s sign-in.","Sign in again on the Emby Bridge plugin page, then run its sync."),
'gone':("No longer available","This title has been removed from the Emby server.","It will stay listed here until the library is tidied up.")}
for k,(h,a,b) in C.items():
    im=Image.new('RGB',(1280,720),(16,20,28)); d=ImageDraw.Draw(im)
    d.ellipse((600,150,680,230),outline=(240,180,70),width=6); d.rounded_rectangle((636,170,644,200),4,fill=(240,180,70)); d.ellipse((635,206,645,216),fill=(240,180,70))
    for t,y,s,w,c in ((h,320,54,'SemiBold',(255,255,255)),(a,410,30,'Regular',(200,208,220)),(b,456,30,'Regular',(200,208,220))): d.text((640,y),t,font=ImageFont.truetype(F%w,s),fill=c,anchor='mm')
    im.save(k+'.png')
    subprocess.check_call(['ffmpeg','-v','error','-y','-loop','1','-framerate','5','-i',k+'.png','-f','lavfi','-i','anullsrc=r=48000:cl=stereo','-t','60','-c:v','libx264','-profile:v','main','-level','3.1','-pix_fmt','yuv420p','-preset','veryfast','-tune','stillimage','-crf','23','-bf','0','-g','300','-keyint_min','300','-sc_threshold','0','-c:a','aac','-b:a','64k','-map_metadata','-1','-fflags','+bitexact',k+'.1m.mp4'])
    subprocess.check_call(['ffmpeg','-v','error','-y','-stream_loop','239','-i',k+'.1m.mp4','-c','copy','-map_metadata','-1','-fflags','+bitexact','-movflags','+faststart',k+'.mp4'])
    subprocess.check_call(['brotli','-9','-f',k+'.mp4'])
