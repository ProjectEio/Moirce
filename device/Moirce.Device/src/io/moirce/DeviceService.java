package io.moirce;

import android.hardware.display.VirtualDisplay;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Bundle;
import android.os.Looper;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;
import org.json.JSONArray;
import org.json.JSONObject;
import java.io.*;
import java.lang.reflect.*;
import java.net.*;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.*;

public final class DeviceService {
    private static final int UDP_CHUNK_SIZE = 1360;
    private static final int VIDEO_RING_SIZE = 16;

    private final LocalServerSocket videoServer;
    private final LocalServerSocket inputServer;
    private final ServerSocket tcpServer;
    private final DatagramSocket udpSocket;
    private final byte[] secret = new byte[16];
    private final String secretHex;

    private volatile SocketAddress videoUdpPeer;
    private volatile LocalSocket videoSocket;
    private volatile Socket directVideoSocket;
    private volatile Socket pendingDirectVideo;
    private final Object directVideoLock = new Object();
    private volatile LocalSocket inputSocket;
    private volatile boolean running = true;
    private volatile boolean recording;
    private volatile MediaCodec activeCodec;
    private volatile String activeEncoderName = "";
    private volatile String activeTransport = "adb";
    private int videoStarts;
    private volatile long encodedFrames;
    private Thread videoThread;
    private final Thread udpThread;
    private final Thread inputStreamThread;
    private final Thread tcpServerThread;

    private final Object inputLock = new Object();
    private final List<TouchPoint> touches = new ArrayList<>();
    private final HashSet<Integer> pressedKeys = new HashSet<>();
    private Object inputManager;
    private Method inject;
    private int width, height;

    private final Object ringLock = new Object();
    private final FramePacket[] videoRing = new FramePacket[VIDEO_RING_SIZE];
    private int nextFrameId;

    private static final class TouchPoint {
        final int id;
        final long downTime;
        float x, y;
        TouchPoint(int id, long downTime, float x, float y) { this.id = id; this.downTime = downTime; this.x = x; this.y = y; }
    }

    private static final class FramePacket {
        final int frameId;
        final long ptsUs;
        final byte flags;
        final byte[] data;
        final int totalChunks;
        FramePacket(int frameId, long ptsUs, byte flags, byte[] data) {
            this.frameId = frameId; this.ptsUs = ptsUs; this.flags = flags; this.data = data;
            this.totalChunks = Math.max(1, (data.length + UDP_CHUNK_SIZE - 1) / UDP_CHUNK_SIZE);
        }
    }

    private DeviceService(String name) throws Exception {
        new SecureRandom().nextBytes(secret);
        StringBuilder hex = new StringBuilder(32);
        for (byte b : secret) hex.append(String.format("%02x", b & 0xff));
        secretHex = hex.toString();

        videoServer = new LocalServerSocket(name + "_video");
        inputServer = new LocalServerSocket(name + "_input");
        tcpServer = new ServerSocket(0);
        udpSocket = new DatagramSocket(0);
        udpSocket.setReceiveBufferSize(256 * 1024);
        udpSocket.setSendBufferSize(2 * 1024 * 1024);
        displayInfo();

        udpThread = new Thread(this::runUdpLoop, "Moirce-udp");
        udpThread.setDaemon(true);
        udpThread.start();

        inputStreamThread = new Thread(this::runInputStreamLoop, "Moirce-input");
        inputStreamThread.setDaemon(true);
        inputStreamThread.start();

        tcpServerThread = new Thread(this::runTcpServerLoop, "Moirce-tcp");
        tcpServerThread.setDaemon(true);
        tcpServerThread.start();
    }

    private void displayInfo() throws Exception {
        Class<?> cls = Class.forName("android.hardware.display.DisplayManagerGlobal");
        Object manager = cls.getMethod("getInstance").invoke(null);
        Object info = cls.getMethod("getDisplayInfo", int.class).invoke(manager, 0);
        if (info == null) throw new IOException("Display 0 unavailable");
        width = info.getClass().getField("logicalWidth").getInt(info);
        height = info.getClass().getField("logicalHeight").getInt(info);
    }

    public static void main(String[] args) throws Exception {
        if (args.length != 1 || !args[0].matches("moirce_[a-f0-9]+")) throw new IllegalArgumentException("Invalid socket name");
        Looper.prepareMainLooper();
        DeviceService service = new DeviceService(args[0]);
        try (LocalServerSocket server = new LocalServerSocket(args[0] + "_control")) {
            System.out.println("READY");
            System.out.flush();
            try (LocalSocket client = server.accept()) {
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
                        switch (command) {
                            case "hello":
                                service.fillStatus(response);
                                response.put("udpPort", service.udpSocket.getLocalPort());
                                response.put("tcpPort", service.tcpServer.getLocalPort());
                                response.put("secret", service.secretHex);
                                response.put("ips", localIpv4Addresses());
                                break;
                            case "status":
                                service.fillStatus(response);
                                break;
                            case "start":
                                service.start(request);
                                break;
                            case "keyframe":
                                service.requestKeyframe();
                                break;
                            case "stop":
                                service.stop();
                                break;
                            case "pointer":
                                service.pointer(request.getInt("action"), request.optInt("pointerId", 0),
                                    (float)request.getDouble("x"), (float)request.getDouble("y"));
                                break;
                            case "key":
                                service.key(request.getInt("key"), request.getInt("action"));
                                break;
                            case "text":
                                service.text(request.getString("text"));
                                break;
                            case "scroll":
                                service.scroll((float)request.getDouble("x"), (float)request.getDouble("y"),
                                    (float)request.getDouble("dx"), (float)request.getDouble("dy"));
                                break;
                            case "quit":
                            case "ping":
                                break;
                            default:
                                throw new IllegalArgumentException("Unknown command");
                        }
                        response.put("ok", true);
                        response.put("deviceTimeUs", System.nanoTime() / 1000);
                    } catch (Throwable failure) {
                        Throwable cause = failure instanceof InvocationTargetException ? failure.getCause() : failure;
                        response.put("ok", false);
                        response.put("error", cause != null ? cause.toString() : failure.toString());
                    }
                    byte[] reply = response.toString().getBytes(StandardCharsets.UTF_8);
                    byte[] framed = new byte[4 + reply.length];
                    ByteBuffer.wrap(framed).putInt(reply.length).put(reply);
                    output.write(framed);
                    output.flush();
                    if (command.equals("quit")) break;
                }
            }
        } finally {
            service.shutdown();
        }
    }

    private void fillStatus(JSONObject response) throws Exception {
        displayInfo();
        response.put("version", 1);
        response.put("width", width);
        response.put("height", height);
        response.put("videoRunning", recording);
        response.put("videoStarts", videoStarts);
        response.put("encodedFrames", encodedFrames);
        response.put("encoder", activeEncoderName);
        response.put("udpActive", videoUdpPeer != null);
        response.put("transport", activeTransport);
    }

    private static JSONArray localIpv4Addresses() {
        JSONArray list = new JSONArray();
        try {
            Enumeration<NetworkInterface> interfaces = NetworkInterface.getNetworkInterfaces();
            while (interfaces != null && interfaces.hasMoreElements()) {
                NetworkInterface iface = interfaces.nextElement();
                if (!iface.isUp() || iface.isLoopback()) continue;
                String ifName = iface.getName().toLowerCase(Locale.ROOT);
                if (ifName.startsWith("tun") || ifName.startsWith("tap") || ifName.startsWith("dummy")
                    || ifName.startsWith("rmnet") || ifName.startsWith("r_rmnet") || ifName.startsWith("ccmni") || ifName.startsWith("ppp")) continue;
                Enumeration<InetAddress> addrs = iface.getInetAddresses();
                while (addrs.hasMoreElements()) {
                    InetAddress addr = addrs.nextElement();
                    if (addr instanceof Inet4Address && !addr.isLoopbackAddress()) list.put(addr.getHostAddress());
                }
            }
        } catch (Exception ignored) { }
        return list;
    }

    private void requestKeyframe() {
        MediaCodec encoder = activeCodec;
        if (encoder == null) return;
        Bundle parameters = new Bundle();
        parameters.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
        encoder.setParameters(parameters);
    }

    private void runUdpLoop() {
        byte[] buffer = new byte[2048];
        DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
        while (running) {
            try {
                packet.setLength(buffer.length);
                udpSocket.receive(packet);
                int len = packet.getLength();
                if (len < 17) continue;
                byte[] receivedSecret = Arrays.copyOfRange(buffer, 0, 16);
                if (!MessageDigest.isEqual(receivedSecret, secret)) continue;
                handleBinaryPacket(buffer, 16, len - 16, packet.getSocketAddress(), null);
            } catch (IOException ignored) {
                if (!running) break;
            } catch (Throwable error) {
                System.err.println("Moirce udp: " + error);
            }
        }
    }

    private void runInputStreamLoop() {
        while (running) {
            try (LocalSocket client = inputServer.accept()) {
                checkPeer(client);
                inputSocket = client;
                readBinaryInputLoop(client.getInputStream(), client.getOutputStream());
            } catch (IOException ignored) {
                if (!running) break;
            } catch (Exception error) {
                if (running) System.err.println("Moirce input: " + error);
            } finally {
                inputSocket = null;
            }
        }
    }

    private void runTcpServerLoop() {
        while (running) {
            try {
                Socket client = tcpServer.accept();
                Thread t = new Thread(() -> handleTcpClient(client), "Moirce-tcp-client");
                t.setDaemon(true);
                t.start();
            } catch (IOException ignored) {
                if (!running) break;
            }
        }
    }

    private void handleTcpClient(Socket client) {
        boolean ownedByVideo = false;
        try {
            client.setTcpNoDelay(true);
            client.setSoTimeout(3000);
            InputStream in = client.getInputStream();
            DataInputStream dis = new DataInputStream(in);
            byte[] header = new byte[17];
            dis.readFully(header);
            byte[] receivedSecret = Arrays.copyOfRange(header, 0, 16);
            if (!MessageDigest.isEqual(receivedSecret, secret)) return;
            client.setSoTimeout(0);
            byte role = header[16];
            if (role == 1) {
                client.setSendBufferSize(65536);
                OutputStream out = client.getOutputStream();
                out.write(0x80);
                out.flush();
                readBinaryInputLoop(in, out);
                return;
            }
            if (role == 2) {
                client.setSendBufferSize(2 * 1024 * 1024);
                synchronized (directVideoLock) {
                    if (pendingDirectVideo != null) {
                        try { pendingDirectVideo.close(); } catch (IOException ignored) { }
                    }
                    pendingDirectVideo = client;
                    ownedByVideo = true;
                    directVideoLock.notifyAll();
                }
            }
        } catch (IOException ignored) {
            if (!running) return;
        } catch (Exception error) {
            if (running) System.err.println("Moirce tcp: " + error);
        } finally {
            if (!ownedByVideo) try { client.close(); } catch (IOException ignored) { }
        }
    }

    private void readBinaryInputLoop(InputStream inStream, OutputStream replyOut) throws Exception {
        DataInputStream in = new DataInputStream(new BufferedInputStream(inStream, 8192));
        while (running) {
            int len;
            try { len = in.readUnsignedShort(); } catch (EOFException eof) { break; }
            if (len < 1 || len > 16384) break;
            byte[] payload = new byte[len];
            in.readFully(payload);
            handleBinaryPacket(payload, 0, len, null, replyOut);
        }
    }

    private void handleBinaryPacket(byte[] buf, int off, int len, SocketAddress udpReplyTo, OutputStream tcpReplyOut) throws Exception {
        ByteBuffer bb = ByteBuffer.wrap(buf, off, len);
        byte op = bb.get();
        switch (op) {
            case 0x01: {
                if (bb.remaining() < 8) return;
                long hostTs = bb.getLong();
                byte[] pong = new byte[17];
                ByteBuffer.wrap(pong).put((byte)0x81).putLong(hostTs).putLong(System.nanoTime() / 1000);
                if (udpReplyTo != null) {
                    udpSocket.send(new DatagramPacket(pong, pong.length, udpReplyTo));
                } else if (tcpReplyOut != null) {
                    tcpReplyOut.write(pong);
                    tcpReplyOut.flush();
                }
                return;
            }
            case 0x02: {
                if (bb.remaining() < 10) return;
                int action = bb.get() & 0xff;
                int pointerId = bb.get() & 0xff;
                float x = bb.getFloat(), y = bb.getFloat();
                pointer(action, pointerId, x, y);
                return;
            }
            case 0x03: {
                if (bb.remaining() < 16) return;
                scroll(bb.getFloat(), bb.getFloat(), bb.getFloat(), bb.getFloat());
                return;
            }
            case 0x04: {
                if (bb.remaining() < 5) return;
                key(bb.getInt(), bb.get() & 0xff);
                return;
            }
            case 0x05: {
                if (bb.remaining() < 2) return;
                int textLen = bb.getShort() & 0xffff;
                if (bb.remaining() < textLen) return;
                byte[] utf8 = new byte[textLen];
                bb.get(utf8);
                text(new String(utf8, StandardCharsets.UTF_8));
                return;
            }
            case 0x06: {
                if (bb.remaining() < 10 || udpReplyTo == null) return;
                int frameId = bb.getInt();
                int baseChunk = bb.getShort() & 0xffff;
                int mask = bb.getInt();
                retransmitChunks(frameId, baseChunk, mask, udpReplyTo);
                return;
            }
            case 0x07: {
                requestKeyframe();
                return;
            }
            case 0x08: {
                if (udpReplyTo == null || bb.remaining() < 8) return;
                videoUdpPeer = udpReplyTo;
                byte[] ack = new byte[17];
                ByteBuffer.wrap(ack).put((byte)0x88).putLong(bb.getLong()).putLong(System.nanoTime() / 1000);
                udpSocket.send(new DatagramPacket(ack, ack.length, udpReplyTo));
            }
        }
    }

    private void retransmitChunks(int frameId, int baseChunk, int mask, SocketAddress target) {
        FramePacket slot;
        synchronized (ringLock) {
            slot = videoRing[Math.floorMod(frameId, VIDEO_RING_SIZE)];
            if (slot == null || slot.frameId != frameId) return;
        }
        byte[] dgram = new byte[25 + UDP_CHUNK_SIZE];
        for (int bit = 0; bit < 32; bit++) {
            if ((mask & (1 << bit)) == 0) continue;
            int chunkIdx = baseChunk + bit;
            if (chunkIdx >= slot.totalChunks) break;
            try { sendUdpChunk(slot, chunkIdx, dgram, target); }
            catch (IOException ignored) { break; }
        }
    }

    private synchronized void start(JSONObject request) throws Exception {
        if (recording) throw new IllegalStateException("Video already active");
        displayInfo();
        final int fps = request.getInt("fps"), bitrate = request.getInt("bitrate"), gop = request.getInt("gop");
        String transport = request.optString("transport", "adb");
        if (transport.equals("udp") && videoUdpPeer == null) transport = "adb";
        if (!transport.equals("udp") && !transport.equals("tcp") && !transport.equals("adb")) transport = "adb";
        if (fps < 1 || fps > 120 || bitrate < 64000 || bitrate > 100000000 || gop < 1) throw new IllegalArgumentException("Invalid video options");
        final String selectedTransport = transport;
        activeTransport = selectedTransport;
        recording = true;
        videoStarts++;
        videoThread = new Thread(() -> encode(fps, bitrate, gop, selectedTransport), "Moirce-video");
        videoThread.start();
    }

    private static MediaCodec createAvcEncoder() throws IOException {
        MediaCodecList list = new MediaCodecList(MediaCodecList.REGULAR_CODECS);
        String c2Software = null;
        for (MediaCodecInfo info : list.getCodecInfos()) {
            if (!info.isEncoder()) continue;
            boolean supportsAvc = false;
            for (String type : info.getSupportedTypes()) {
                if (type.equalsIgnoreCase("video/avc")) { supportsAvc = true; break; }
            }
            if (!supportsAvc) continue;
            String name = info.getName();
            if (!name.startsWith("c2.android.") && !name.startsWith("OMX.google.")) {
                return MediaCodec.createByCodecName(name);
            }
            if (name.startsWith("c2.android.") && c2Software == null) c2Software = name;
        }
        if (c2Software != null) return MediaCodec.createByCodecName(c2Software);
        return MediaCodec.createEncoderByType("video/avc");
    }

    private static boolean tryConfigure(MediaCodec codec, MediaFormat f) {
        try {
            codec.configure(f, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            return true;
        } catch (Exception ignored) {
            codec.reset();
            return false;
        }
    }

    private static void configureEncoder(MediaCodec codec, int w, int h, int fps, int bitrate, int gop) {
        long repeatUs = 1000000L / fps;
        MediaFormat f = baseFormat(w, h, fps, bitrate, gop);
        f.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline);
        f.setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR);
        f.setInteger("max-bframes", 0);
        f.setInteger("latency", 0);
        f.setInteger(MediaFormat.KEY_PRIORITY, 0);
        f.setInteger(MediaFormat.KEY_OPERATING_RATE, fps);
        f.setLong("repeat-previous-frame-after", repeatUs);
        f.setFloat("max-fps-to-encoder", fps);
        if (tryConfigure(codec, f)) return;

        int[] candidateFps = fps > 30 ? new int[]{fps, 30} : new int[]{fps};
        for (int levelFps : candidateFps) {
            for (boolean withMaxFps : new boolean[]{true, false}) {
                f = baseFormat(w, h, levelFps, bitrate, gop);
                f.setInteger(MediaFormat.KEY_PRIORITY, 0);
                f.setLong("repeat-previous-frame-after", repeatUs);
                if (withMaxFps) f.setFloat("max-fps-to-encoder", fps);
                if (tryConfigure(codec, f)) return;
            }
        }
        codec.configure(baseFormat(w, h, Math.min(fps, 30), bitrate, gop), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
    }

    private static MediaFormat baseFormat(int w, int h, int fps, int bitrate, int gop) {
        MediaFormat f = MediaFormat.createVideoFormat("video/avc", w, h);
        f.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
        f.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
        f.setInteger(MediaFormat.KEY_FRAME_RATE, fps);
        f.setFloat(MediaFormat.KEY_I_FRAME_INTERVAL, (float)gop / fps);
        return f;
    }

    private Socket awaitDirectVideoSocket() throws InterruptedException {
        long deadline = System.currentTimeMillis() + 1500;
        synchronized (directVideoLock) {
            while (pendingDirectVideo == null && recording) {
                long rem = deadline - System.currentTimeMillis();
                if (rem <= 0) return null;
                directVideoLock.wait(rem);
            }
            Socket s = pendingDirectVideo;
            pendingDirectVideo = null;
            return s;
        }
    }

    private void encode(int fps, int bitrate, int gop, String transport) {
        MediaCodec codec = null; Surface surface = null; AutoCloseable mirror = null;
        LocalSocket acceptedLocal = null;
        Socket acceptedDirect = null;
        boolean useUdp = transport.equals("udp");
        try {
            OutputStream streamOut = null;
            SocketAddress udpTarget = useUdp ? videoUdpPeer : null;
            if (transport.equals("tcp")) {
                acceptedDirect = awaitDirectVideoSocket();
                if (acceptedDirect == null) throw new IOException("Direct TCP video socket timeout");
                directVideoSocket = acceptedDirect;
                streamOut = acceptedDirect.getOutputStream();
            } else if (!useUdp) {
                acceptedLocal = videoServer.accept();
                checkPeer(acceptedLocal);
                videoSocket = acceptedLocal;
                acceptedLocal.setSendBufferSize(2 * 1024 * 1024);
                streamOut = acceptedLocal.getOutputStream();
            }

            int w = width & ~1, h = height & ~1;
            codec = createAvcEncoder();
            activeEncoderName = codec.getName();
            configureEncoder(codec, w, h, fps, bitrate, gop);
            surface = codec.createInputSurface();
            mirror = mirror(surface, w, h);
            codec.start();
            activeCodec = codec;

            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            byte[] sendBuf = new byte[512 * 1024];
            byte[] udpDgram = useUdp ? new byte[25 + UDP_CHUNK_SIZE] : null;
            byte[] configBytes = null;

            while (recording) {
                int index = codec.dequeueOutputBuffer(info, 10000);
                if (index < 0) continue;
                try {
                    if (info.size <= 0) continue;
                    ByteBuffer data = codec.getOutputBuffer(index);
                    data.position(info.offset);
                    data.limit(info.offset + info.size);
                    if (useUdp) {
                        configBytes = emitUdpFrame(info, data, configBytes, udpDgram, udpTarget);
                    } else {
                        sendBuf = emitStreamFrame(info, data, sendBuf, streamOut);
                    }
                } finally { codec.releaseOutputBuffer(index, false); }
            }
        } catch (Throwable error) {
            if (recording) System.err.println("Moirce video: " + error);
        } finally {
            activeCodec = null;
            closeQuietly(mirror);
            if (surface != null) surface.release();
            if (codec != null) { try { codec.stop(); } catch (Exception ignored) { } codec.release(); }
            closeQuietly(acceptedLocal);
            closeQuietly(acceptedDirect);
            videoSocket = null;
            directVideoSocket = null;
            recording = false;
        }
    }

    private byte[] emitUdpFrame(MediaCodec.BufferInfo info, ByteBuffer data, byte[] configBytes, byte[] dgram, SocketAddress target) throws IOException {
        boolean isConfig = (info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
        boolean isKey = (info.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0;
        if (isConfig) {
            byte[] nextConfig = new byte[info.size];
            data.get(nextConfig);
            return nextConfig;
        }
        byte[] payload;
        if (isKey && configBytes != null) {
            payload = new byte[configBytes.length + info.size];
            System.arraycopy(configBytes, 0, payload, 0, configBytes.length);
            data.get(payload, configBytes.length, info.size);
        } else {
            payload = new byte[info.size];
            data.get(payload);
        }
        int frameId = nextFrameId++;
        FramePacket slot = new FramePacket(frameId, info.presentationTimeUs, (byte)(info.flags & 0xff), payload);
        synchronized (ringLock) { videoRing[Math.floorMod(frameId, VIDEO_RING_SIZE)] = slot; }
        for (int c = 0; c < slot.totalChunks; c++) sendUdpChunk(slot, c, dgram, target);
        encodedFrames++;
        return configBytes;
    }

    private byte[] emitStreamFrame(MediaCodec.BufferInfo info, ByteBuffer data, byte[] sendBuf, OutputStream streamOut) throws IOException {
        int needed = 16 + info.size;
        if (sendBuf.length < needed) sendBuf = new byte[needed];
        ByteBuffer hdr = ByteBuffer.wrap(sendBuf, 0, 16);
        hdr.putLong(info.presentationTimeUs);
        hdr.putInt(info.flags);
        hdr.putInt(info.size);
        data.get(sendBuf, 16, info.size);
        streamOut.write(sendBuf, 0, needed);
        streamOut.flush();
        if ((info.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) == 0) encodedFrames++;
        return sendBuf;
    }

    private static void closeQuietly(AutoCloseable closeable) {
        if (closeable != null) try { closeable.close(); } catch (Exception ignored) { }
    }

    private void sendUdpChunk(FramePacket slot, int chunkIdx, byte[] dgram, SocketAddress target) throws IOException {
        int offset = chunkIdx * UDP_CHUNK_SIZE;
        int chunkLen = Math.min(UDP_CHUNK_SIZE, slot.data.length - offset);
        ByteBuffer hdr = ByteBuffer.wrap(dgram, 0, 25);
        hdr.put((byte)'M').put((byte)'V').put((byte)'0').put((byte)'1');
        hdr.putInt(slot.frameId);
        hdr.putLong(slot.ptsUs);
        hdr.put(slot.flags);
        hdr.putShort((short)chunkIdx);
        hdr.putShort((short)slot.totalChunks);
        hdr.putInt(slot.data.length);
        System.arraycopy(slot.data, offset, dgram, 25, chunkLen);
        udpSocket.send(new DatagramPacket(dgram, 25 + chunkLen, target));
    }

    private AutoCloseable mirror(Surface surface, int w, int h) throws Exception {
        Method create = Class.forName("android.hardware.display.DisplayManager").getMethod("createVirtualDisplay", String.class, int.class, int.class, int.class, Surface.class);
        VirtualDisplay display = (VirtualDisplay)create.invoke(null, "Moirce", w, h, 0, surface);
        return display::release;
    }

    private synchronized void stop() throws Exception {
        recording = false;
        synchronized (directVideoLock) { directVideoLock.notifyAll(); }
        closeQuietly(videoSocket);
        closeQuietly(directVideoSocket);
        if (videoThread != null) {
            videoThread.join(3000);
            if (videoThread.isAlive()) throw new IOException("Video worker failed to stop");
            videoThread = null;
        }
    }

    private void shutdown() throws Exception {
        running = false;
        stop();
        releaseInput();
        synchronized (directVideoLock) {
            closeQuietly(pendingDirectVideo);
            pendingDirectVideo = null;
            directVideoLock.notifyAll();
        }
        closeQuietly(udpSocket);
        closeQuietly(tcpServer);
        closeQuietly(inputServer);
        closeQuietly(videoServer);
    }

    private void send(InputEvent event) throws Exception {
        if (inject == null) {
            Class<?> cls = Class.forName("android.hardware.input.InputManagerGlobal");
            inputManager = cls.getMethod("getInstance").invoke(null);
            inject = cls.getMethod("injectInputEvent", InputEvent.class, int.class);
        }
        if (!(Boolean)inject.invoke(inputManager, event, 0)) throw new IOException("Input injection rejected by device");
    }

    private void pointer(int action, int pointerId, float x, float y) throws Exception {
        if (action < 0 || action > 3) throw new IllegalArgumentException("Invalid touch action");
        synchronized (inputLock) {
            long now = SystemClock.uptimeMillis();
            int idx = -1;
            for (int i = 0; i < touches.size(); i++) {
                if (touches.get(i).id == pointerId) { idx = i; break; }
            }
            if (action == MotionEvent.ACTION_DOWN) {
                if (idx >= 0) {
                    touches.get(idx).x = x; touches.get(idx).y = y;
                    return;
                }
                if (touches.size() >= 10) throw new IllegalStateException("Too many active touch contacts");
                touches.add(new TouchPoint(pointerId, touches.isEmpty() ? now : touches.get(0).downTime, x, y));
                idx = touches.size() - 1;
                int evAction = touches.size() == 1 ? MotionEvent.ACTION_DOWN
                    : (MotionEvent.ACTION_POINTER_DOWN | (idx << MotionEvent.ACTION_POINTER_INDEX_SHIFT));
                emitTouch(touches.get(0).downTime, now, evAction);
                return;
            }
            if (action == MotionEvent.ACTION_CANCEL) {
                if (touches.isEmpty()) return;
                emitTouch(touches.get(0).downTime, now, MotionEvent.ACTION_CANCEL);
                touches.clear();
                return;
            }
            if (idx < 0) throw new IllegalStateException("No active touch contact for pointer " + pointerId);
            touches.get(idx).x = x;
            touches.get(idx).y = y;
            if (action == MotionEvent.ACTION_MOVE) {
                emitTouch(touches.get(0).downTime, now, MotionEvent.ACTION_MOVE);
                return;
            }
            int evAction = touches.size() == 1 ? MotionEvent.ACTION_UP
                : (MotionEvent.ACTION_POINTER_UP | (idx << MotionEvent.ACTION_POINTER_INDEX_SHIFT));
            emitTouch(touches.get(0).downTime, now, evAction);
            touches.remove(idx);
        }
    }

    private void emitTouch(long downTime, long eventTime, int action) throws Exception {
        int count = touches.size();
        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[count];
        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[count];
        for (int i = 0; i < count; i++) {
            TouchPoint p = touches.get(i);
            props[i] = new MotionEvent.PointerProperties();
            props[i].id = p.id;
            props[i].toolType = MotionEvent.TOOL_TYPE_FINGER;
            coords[i] = new MotionEvent.PointerCoords();
            coords[i].x = p.x;
            coords[i].y = p.y;
            coords[i].pressure = 1.0f;
            coords[i].size = 1.0f;
        }
        MotionEvent event = MotionEvent.obtain(downTime, eventTime, action, count, props, coords, 0, 0, 1, 1, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
        try { send(event); } finally { event.recycle(); }
    }

    private void key(int code, int action) throws Exception {
        if (action != 0 && action != 1) throw new IllegalArgumentException("Invalid key action");
        synchronized (inputLock) {
            long now = SystemClock.uptimeMillis();
            send(new KeyEvent(now, now, action, code, 0, 0, KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD));
            if (action == 0) pressedKeys.add(code); else pressedKeys.remove(code);
        }
    }

    private void text(String text) throws Exception {
        KeyEvent[] events = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD).getEvents(text.toCharArray());
        if (events == null) throw new IllegalArgumentException("Text cannot be represented by Android's virtual key map");
        synchronized (inputLock) {
            for (KeyEvent event : events) send(event);
        }
    }

    private void scroll(float x, float y, float dx, float dy) throws Exception {
        MotionEvent.PointerProperties property = new MotionEvent.PointerProperties();
        property.id = 0; property.toolType = MotionEvent.TOOL_TYPE_MOUSE;
        MotionEvent.PointerCoords coordinate = new MotionEvent.PointerCoords();
        coordinate.x = x; coordinate.y = y;
        coordinate.setAxisValue(MotionEvent.AXIS_HSCROLL, dx);
        coordinate.setAxisValue(MotionEvent.AXIS_VSCROLL, dy);
        long now = SystemClock.uptimeMillis();
        MotionEvent event = MotionEvent.obtain(now, now, MotionEvent.ACTION_SCROLL, 1,
            new MotionEvent.PointerProperties[]{property}, new MotionEvent.PointerCoords[]{coordinate},
            0, 0, 1, 1, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        synchronized (inputLock) {
            try { send(event); } finally { event.recycle(); }
        }
    }

    private void releaseInput() {
        synchronized (inputLock) {
            for (int code : new HashSet<>(pressedKeys)) try { key(code, 1); } catch (Exception ignored) { }
            if (!touches.isEmpty()) try { pointer(MotionEvent.ACTION_CANCEL, touches.get(0).id, 0, 0); } catch (Exception ignored) { }
        }
    }

    private static void checkPeer(LocalSocket socket) throws IOException {
        int uid = socket.getPeerCredentials().getUid();
        if (uid != 0 && uid != 2000) throw new IOException("Only the authorized ADB daemon may connect");
    }
}
