package io.moirce;

import android.graphics.Rect;
import android.hardware.display.VirtualDisplay;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;
import org.json.JSONObject;
import java.io.*;
import java.lang.reflect.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.HashSet;

/** Moirce protocol v1. Runs as the user-authorized ADB shell; no APK, root or scrcpy dependency. */
public final class DeviceService {
    private final LocalServerSocket videoServer;
    private volatile LocalSocket videoSocket;
    private volatile boolean recording;
    private volatile MediaCodec activeCodec;
    private int videoStarts;
    private volatile long encodedFrames;
    private Thread videoThread;
    private long touchDown;
    private boolean touching;
    private final HashSet<Integer> pressedKeys = new HashSet<>();
    private Object inputManager;
    private Method inject;
    private int width, height, layerStack;

    private DeviceService(String name) throws Exception {
        videoServer = new LocalServerSocket(name + "_video");
        displayInfo();
    }
    private void displayInfo() throws Exception {
        Class<?> cls = Class.forName("android.hardware.display.DisplayManagerGlobal");
        Object manager = cls.getMethod("getInstance").invoke(null);
        Object info = cls.getMethod("getDisplayInfo", int.class).invoke(manager, 0);
        if (info == null) throw new IOException("Display 0 unavailable");
        width = info.getClass().getField("logicalWidth").getInt(info);
        height = info.getClass().getField("logicalHeight").getInt(info);
        layerStack = info.getClass().getField("layerStack").getInt(info);
    }
    public static void main(String[] args) throws Exception {
        if (args.length != 1 || !args[0].matches("moirce_[a-f0-9]+")) throw new IllegalArgumentException("Invalid socket name");
        Looper.prepareMainLooper();
        DeviceService service = new DeviceService(args[0]);
        try (LocalServerSocket server = new LocalServerSocket(args[0] + "_control"); LocalSocket client = server.accept()) {
            checkPeer(client);
            DataInputStream input = new DataInputStream(client.getInputStream());
            DataOutputStream output = new DataOutputStream(client.getOutputStream());
            while (true) {
                int length;
                try { length = input.readInt(); } catch (EOFException end) { break; }
                if (length < 1 || length > 65536) throw new IOException("Control message too large");
                byte[] bytes = new byte[length]; input.readFully(bytes);
                JSONObject request = new JSONObject(new String(bytes, StandardCharsets.UTF_8));
                JSONObject response = new JSONObject();
                String command = request.getString("command");
                try {
                    if (command.equals("hello") || command.equals("status")) {
                        service.displayInfo(); response.put("version", 1); response.put("width", service.width); response.put("height", service.height);
                        response.put("videoRunning", service.recording); response.put("videoStarts", service.videoStarts); response.put("encodedFrames", service.encodedFrames);
                    } else if (command.equals("start")) service.start(request);
                    else if (command.equals("keyframe")) {
                        MediaCodec encoder = service.activeCodec;
                        if (encoder != null) { android.os.Bundle parameters = new android.os.Bundle(); parameters.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0); encoder.setParameters(parameters); }
                    }
                    else if (command.equals("stop")) service.stop();
                    else if (command.equals("pointer")) service.pointer(request);
                    else if (command.equals("key")) service.key(request.getInt("key"), request.getInt("action"));
                    else if (command.equals("text")) service.text(request.getString("text"));
                    else if (command.equals("scroll")) service.scroll(request);
                    else if (!command.equals("quit") && !command.equals("ping")) throw new IllegalArgumentException("Unknown command");
                    response.put("ok", true); response.put("deviceTimeUs", System.nanoTime() / 1000);
                } catch (Throwable failure) {
                    Throwable cause = failure instanceof InvocationTargetException ? failure.getCause() : failure;
                    response.put("ok", false); response.put("error", cause.toString());
                }
                byte[] reply = response.toString().getBytes(StandardCharsets.UTF_8);
                output.writeInt(reply.length); output.write(reply); output.flush();
                if (command.equals("quit")) break;
            }
        } finally {
            service.stop(); service.releaseInput(); service.videoServer.close();
        }
    }
    private synchronized void start(JSONObject request) throws Exception {
        if (recording) throw new IllegalStateException("Video already active");
        displayInfo();
        final int fps = request.getInt("fps"), bitrate = request.getInt("bitrate"), gop = request.getInt("gop");
        if (fps < 1 || fps > 120 || bitrate < 64000 || bitrate > 100000000 || gop < 1) throw new IllegalArgumentException("Invalid video options");
        recording = true;
        videoStarts++;
        videoThread = new Thread(() -> encode(fps, bitrate, gop), "Moirce-video");
        videoThread.start();
    }
    private void encode(int fps, int bitrate, int gop) {
        MediaCodec codec = null; Surface surface = null; AutoCloseable mirror = null;
        try (LocalSocket socket = videoServer.accept()) {
            checkPeer(socket);
            videoSocket = socket;
            socket.setSendBufferSize(65536);
            DataOutputStream output = new DataOutputStream(socket.getOutputStream());
            MediaFormat format = MediaFormat.createVideoFormat("video/avc", width & ~1, height & ~1);
            format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            format.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
            format.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
            format.setFloat(MediaFormat.KEY_I_FRAME_INTERVAL, (float)gop / fps);
            format.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline);
            format.setInteger("max-bframes", 0);
            format.setInteger("latency", 0);
            format.setLong("repeat-previous-frame-after", 1000000L / fps);
            format.setFloat("max-fps-to-encoder", fps);
            codec = MediaCodec.createEncoderByType("video/avc");
            format.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR);
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            surface = codec.createInputSurface();
            mirror = mirror(surface, width & ~1, height & ~1);
            codec.start();
            activeCodec = codec;
            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            byte[] transfer = new byte[65536];
            while (recording) {
                int index = codec.dequeueOutputBuffer(info, 10000);
                if (index < 0) continue;
                try {
                    if (info.size == 0) continue;
                    // Length-framed output avoids waiting for the next Annex B start code.
                    output.writeLong(info.presentationTimeUs); output.writeInt(info.flags); output.writeInt(info.size);
                    ByteBuffer data = codec.getOutputBuffer(index);
                    data.position(info.offset); data.limit(info.offset + info.size);
                    while (data.hasRemaining()) { int count = Math.min(data.remaining(), transfer.length); data.get(transfer, 0, count); output.write(transfer, 0, count); }
                    output.flush();
                    if ((info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0) encodedFrames++;
                } finally { codec.releaseOutputBuffer(index, false); }
            }
        } catch (Throwable error) {
            if (recording) System.err.println("Moirce video: " + error);
        } finally {
            activeCodec = null;
            if (mirror != null) try { mirror.close(); } catch (Exception ignored) { }
            if (surface != null) surface.release();
            if (codec != null) { try { codec.stop(); } catch (Exception ignored) { } codec.release(); }
            videoSocket = null; recording = false;
        }
    }
    private AutoCloseable mirror(Surface surface, int w, int h) throws Exception {
        try {
            Method create = Class.forName("android.hardware.display.DisplayManager").getMethod("createVirtualDisplay", String.class, int.class, int.class, int.class, Surface.class);
            VirtualDisplay display = (VirtualDisplay)create.invoke(null, "Moirce", w, h, 0, surface);
            return display::release;
        } catch (NoSuchMethodException unavailable) {
            Class<?> sc = Class.forName("android.view.SurfaceControl");
            IBinder display = (IBinder)sc.getMethod("createDisplay", String.class, boolean.class).invoke(null, "Moirce", false);
            try {
                sc.getMethod("openTransaction").invoke(null);
                try {
                    sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, display, surface);
                    sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class).invoke(null, display, 0, new Rect(0,0,width,height), new Rect(0,0,w,h));
                    sc.getMethod("setDisplayLayerStack", IBinder.class, int.class).invoke(null, display, layerStack);
                } finally { sc.getMethod("closeTransaction").invoke(null); }
                return () -> sc.getMethod("destroyDisplay", IBinder.class).invoke(null, display);
            } catch (Exception error) { sc.getMethod("destroyDisplay", IBinder.class).invoke(null, display); throw error; }
        }
    }
    private synchronized void stop() throws Exception {
        recording = false;
        if (videoSocket != null) videoSocket.close();
        // The host connects the video socket before START; accept cannot remain orphaned.
        if (videoThread != null) {
            videoThread.join(3000);
            if (videoThread.isAlive()) throw new IOException("Video worker failed to stop");
            videoThread = null;
        }
    }
    private void send(InputEvent event) throws Exception {
        if (inject == null) {
            Class<?> cls;
            try { cls = Class.forName("android.hardware.input.InputManagerGlobal"); }
            catch (ClassNotFoundException older) { cls = Class.forName("android.hardware.input.InputManager"); }
            inputManager = cls.getMethod("getInstance").invoke(null);
            inject = cls.getMethod("injectInputEvent", InputEvent.class, int.class);
        }
        if (!(Boolean)inject.invoke(inputManager, event, 0)) throw new IOException("Input injection rejected by device");
    }
    private void pointer(JSONObject request) throws Exception {
        int action = request.getInt("action");
        if (action != 0 && action != 1 && action != 2 && action != 3) throw new IllegalArgumentException("Invalid touch action");
        long now = SystemClock.uptimeMillis();
        if (action == MotionEvent.ACTION_DOWN) { touchDown = now; touching = true; }
        if (action != MotionEvent.ACTION_DOWN && !touching) throw new IllegalStateException("No active touch contact");
        MotionEvent event = MotionEvent.obtain(touchDown, now, action, (float)request.getDouble("x"), (float)request.getDouble("y"), 0);
        event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
        try { send(event); } finally { event.recycle(); }
        if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL) touching = false;
    }
    private void key(int code, int action) throws Exception {
        if (action != 0 && action != 1) throw new IllegalArgumentException("Invalid key action");
        long now = SystemClock.uptimeMillis();
        send(new KeyEvent(now, now, action, code, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
        if (action == 0) pressedKeys.add(code); else pressedKeys.remove(code);
    }
    private void text(String text) throws Exception {
        KeyEvent[] events = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD).getEvents(text.toCharArray());
        if (events == null) throw new IllegalArgumentException("Text cannot be represented by Android's virtual key map");
        for (KeyEvent event : events) send(event);
    }
    private void scroll(JSONObject request) throws Exception {
        MotionEvent.PointerProperties property = new MotionEvent.PointerProperties(); property.id = 0; property.toolType = MotionEvent.TOOL_TYPE_MOUSE;
        MotionEvent.PointerCoords coordinate = new MotionEvent.PointerCoords(); coordinate.x = (float)request.getDouble("x"); coordinate.y = (float)request.getDouble("y");
        coordinate.setAxisValue(MotionEvent.AXIS_HSCROLL, (float)request.getDouble("dx")); coordinate.setAxisValue(MotionEvent.AXIS_VSCROLL, (float)request.getDouble("dy"));
        long now = SystemClock.uptimeMillis();
        MotionEvent event = MotionEvent.obtain(now, now, MotionEvent.ACTION_SCROLL, 1, new MotionEvent.PointerProperties[]{property}, new MotionEvent.PointerCoords[]{coordinate}, 0, 0, 1, 1, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        try { send(event); } finally { event.recycle(); }
    }
    private void releaseInput() {
        for (int code : new HashSet<Integer>(pressedKeys)) try { key(code, 1); } catch (Exception ignored) { }
        if (touching) try { pointer(new JSONObject().put("action", 3).put("x", 0).put("y", 0)); } catch (Exception ignored) { }
    }
    private static void checkPeer(LocalSocket socket) throws IOException {
        int uid = socket.getPeerCredentials().getUid();
        if (uid != 0 && uid != 2000) throw new IOException("Only the authorized ADB daemon may connect");
    }
}
