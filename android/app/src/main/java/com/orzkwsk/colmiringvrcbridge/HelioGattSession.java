package com.orzkwsk.colmiringvrcbridge;

import android.annotation.SuppressLint;
import android.bluetooth.BluetoothGatt;
import android.bluetooth.BluetoothGattCharacteristic;
import android.bluetooth.BluetoothGattDescriptor;
import android.bluetooth.BluetoothGattService;
import android.bluetooth.BluetoothStatusCodes;
import android.os.Build;
import android.os.Handler;
import android.os.SystemClock;

import java.util.ArrayDeque;
import java.util.List;
import java.util.UUID;
import java.util.function.BiConsumer;
import java.util.function.BooleanSupplier;

@SuppressLint("MissingPermission")
final class HelioGattSession {
    private static UUID standard(String id) { return UUID.fromString("0000" + id + "-0000-1000-8000-00805f9b34fb"); }
    private static UUID huami(String id) { return UUID.fromString("0000" + id + "-0000-3512-2118-0009af100700"); }
    private static final UUID CONTROL_IN = huami("0017"), MEASUREMENT = standard("2a37");
    private static final int WRITABLE = BluetoothGattCharacteristic.PROPERTY_WRITE
            | BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE;
    private static final Runnable IGNORE = () -> {};
    private enum Phase { CHALLENGE, PROOF, SERVICES, STARTING, STREAMING, CLOSING }
    private record Operation(boolean descriptor, UUID uuid, BooleanSupplier begin, Runnable done) {}

    private final BluetoothGatt gatt;
    private final Handler worker;
    private final RingConnection.Listener listener;
    private final Runnable ready;
    private final BiConsumer<String, Boolean> failure;
    private final HelioProtocol protocol;
    private final ArrayDeque<Operation> queue = new ArrayDeque<>();
    private final Runnable tick = this::poll;
    private final Runnable timeout = () -> fail("Helio GATT 操作がタイムアウトしました");
    private BluetoothGattCharacteristic tx, rx, hrs;
    private Phase phase = Phase.CHALLENGE;
    private Operation pending;
    private boolean startRequested, closed;
    private long nextBattery;

    HelioGattSession(BluetoothGatt gatt, Handler worker, RingConnection.Listener listener, byte[] key,
                     Runnable ready, BiConsumer<String, Boolean> failure) {
        this.gatt = gatt;
        this.worker = worker;
        this.listener = listener;
        this.ready = ready;
        this.failure = failure;
        protocol = new HelioProtocol(key);
    }

    void start() {
        BluetoothGattService control = gatt.getService(standard("fee0")), heart = gatt.getService(standard("180d"));
        tx = control == null ? null : control.getCharacteristic(huami("0016"));
        rx = control == null ? null : control.getCharacteristic(CONTROL_IN);
        hrs = heart == null ? null : heart.getCharacteristic(MEASUREMENT);
        if (tx == null || (tx.getProperties() & WRITABLE) == 0 || rx == null || hrs == null) {
            fail("Helio の FEE0 (0016/0017) または心拍 (180D/2A37) が見つかりません");
            return;
        }
        listener.onStage("Helio を認証中…");
        subscribe(rx, () -> {
            if (phase == Phase.CHALLENGE) send(HelioProtocol.AUTH, protocol.beginAuth(), IGNORE);
        });
    }

    // All callbacks and native operations run on RingConnection's worker.
    private void enqueue(Operation op) {
        if (closed) return;
        if (queue.size() >= 128) { fail("Helio の GATT キューが満杯です"); return; }
        queue.addLast(op);
        pump();
    }

    private void pump() {
        if (closed || pending != null || queue.isEmpty()) return;
        pending = queue.removeFirst();
        try {
            if (!pending.begin().getAsBoolean()) { fail("Helio GATT 操作を開始できませんでした"); return; }
            worker.postDelayed(timeout, 3_000);
        } catch (SecurityException | IllegalStateException ex) { fail("Helio GATT にアクセスできません"); }
    }

    void completed(boolean descriptor, UUID uuid, int status) {
        if (closed || pending == null || pending.descriptor() != descriptor || !pending.uuid().equals(uuid)) return;
        worker.removeCallbacks(timeout);
        Runnable done = pending.done();
        pending = null;
        if (status != BluetoothGatt.GATT_SUCCESS) { fail("Helio GATT 書き込み失敗 (" + status + ")"); return; }
        done.run();
        pump();
    }

    @SuppressWarnings("deprecation")
    private void subscribe(BluetoothGattCharacteristic item, Runnable done) {
        BluetoothGattDescriptor config = item.getDescriptor(RingProtocol.CCCD);
        int properties = item.getProperties();
        boolean notify = (properties & BluetoothGattCharacteristic.PROPERTY_NOTIFY) != 0;
        if (config == null || (!notify && (properties & BluetoothGattCharacteristic.PROPERTY_INDICATE) == 0)) {
            fail("Helio の通知を購読できません (" + item.getUuid() + ")");
            return;
        }
        byte[] value = notify ? BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE : BluetoothGattDescriptor.ENABLE_INDICATION_VALUE;
        enqueue(new Operation(true, RingProtocol.CCCD, () -> {
            if (!gatt.setCharacteristicNotification(item, true)) return false;
            if (Build.VERSION.SDK_INT >= 33) return gatt.writeDescriptor(config, value) == BluetoothStatusCodes.SUCCESS;
            return config.setValue(value) && gatt.writeDescriptor(config);
        }, done));
    }

    @SuppressWarnings("deprecation")
    private void write(BluetoothGattCharacteristic item, byte[] bytes, Runnable done) {
        int type = (item.getProperties() & BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE) != 0
                ? BluetoothGattCharacteristic.WRITE_TYPE_NO_RESPONSE : BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT;
        enqueue(new Operation(false, item.getUuid(), () -> {
            if (Build.VERSION.SDK_INT >= 33) return gatt.writeCharacteristic(item, bytes, type) == BluetoothStatusCodes.SUCCESS;
            item.setWriteType(type);
            return item.setValue(bytes) && gatt.writeCharacteristic(item);
        }, done));
    }

    private void send(int endpoint, byte[] payload, Runnable done) {
        List<byte[]> frames = protocol.encode(endpoint, payload);
        for (int i = 0; i < frames.size(); i++) write(tx, frames.get(i), i == frames.size() - 1 ? done : IGNORE);
    }

    void receive(UUID uuid, byte[] bytes) {
        if (closed || phase == Phase.CLOSING) return;
        if (MEASUREMENT.equals(uuid)) {
            int bpm = HelioProtocol.heartRate(bytes);
            if (startRequested && bpm > 0) listener.onSample(new RingProtocol.Sample(bpm, -1, false, 0));
            return;
        }
        if (!CONTROL_IN.equals(uuid)) return;
        try {
            HelioProtocol.Message msg = protocol.receive(bytes);
            if (msg == null) return;
            if (msg.ack() != null && (rx.getProperties() & WRITABLE) != 0) write(rx, msg.ack(), IGNORE);
            handle(msg.endpoint(), msg.payload());
        } catch (IllegalArgumentException | IllegalStateException ex) { fail(ex.getMessage()); }
    }

    private void handle(int ep, byte[] p) {
        if (p.length == 0) return;
        if (ep == HelioProtocol.AUTH && p[0] == 16) {
            if (phase == Phase.CHALLENGE && p.length >= 2 && p[1] == 4) {
                byte[] proof = protocol.answer(p);
                phase = Phase.PROOF;
                send(ep, proof, IGNORE);
            } else if (phase == Phase.PROOF && p.length >= 3 && p[1] == 5) {
                if (p[2] != 1) {
                    failure.accept(String.format(java.util.Locale.ROOT,
                            "Helio 認証失敗 (0x%02X)。選択したリングの AuthKey を確認してください。", p[2] & 255), true);
                    return;
                }
                phase = Phase.SERVICES;
                send(HelioProtocol.SERVICES, new byte[]{3}, IGNORE);
            }
        } else if (ep == HelioProtocol.SERVICES && phase == Phase.SERVICES && p[0] == 4) {
            protocol.setEndpoints(p);
            phase = Phase.STARTING;
            listener.onStage("Helio の心拍通知を購読中…");
            subscribe(hrs, () -> {
                if (phase != Phase.STARTING) return;
                startRequested = true;
                send(HelioProtocol.HEART, new byte[]{4,1}, this::streaming);
            });
        } else if (ep == HelioProtocol.CONNECTION && p.length == 1 && p[0] == 3 && protocol.endpoints.containsKey(ep)) {
            send(ep, new byte[]{4}, IGNORE);
        } else if (ep == HelioProtocol.HEART && p.length == 2 && p[0] == 5 && p[1] != 0) {
            listener.onSample(new RingProtocol.Sample(0, -1, false, p[1] & 255));
        } else if (ep == HelioProtocol.BATTERY && p.length == 21 && p[0] == 4 && (p[2] & 255) <= 100 && (p[3] & 255) <= 1) {
            listener.onSample(new RingProtocol.Sample(0, p[2] & 255, p[3] == 1, 0));
        }
    }

    private void streaming() {
        if (phase != Phase.STARTING) return;
        phase = Phase.STREAMING;
        ready.run();
        batteryIfDue();
        worker.postDelayed(tick, 1_000);
    }

    private void batteryIfDue() {
        long now = SystemClock.uptimeMillis();
        if (protocol.endpoints.containsKey(HelioProtocol.BATTERY) && now >= nextBattery) {
            nextBattery = now + 60_000;
            send(HelioProtocol.BATTERY, new byte[]{3}, () -> listener.onPoll(true, BluetoothGatt.GATT_SUCCESS));
        }
    }

    private void poll() {
        if (closed || phase != Phase.STREAMING) return;
        long next = SystemClock.uptimeMillis() + 1_000;
        send(HelioProtocol.HEART, new byte[]{4,2}, () -> {
            if (phase != Phase.STREAMING) return;
            listener.onPoll(false, BluetoothGatt.GATT_SUCCESS);
            batteryIfDue();
            worker.postAtTime(tick, next);
        });
    }

    void stop(Runnable done) {
        phase = Phase.CLOSING;
        worker.removeCallbacks(tick);
        if (startRequested) send(HelioProtocol.HEART, new byte[]{4,0}, done);
        else done.run();
    }

    private void fail(String reason) { failure.accept(reason, false); }

    void close() {
        closed = true;
        worker.removeCallbacks(tick);
        worker.removeCallbacks(timeout);
        queue.clear();
        pending = null;
    }
}
