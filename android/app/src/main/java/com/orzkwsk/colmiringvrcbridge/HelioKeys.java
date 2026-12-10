package com.orzkwsk.colmiringvrcbridge;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.text.InputType;
import android.util.Base64;
import android.view.View;
import android.widget.EditText;

import java.security.GeneralSecurityException;
import java.security.KeyStore;
import java.io.IOException;
import java.util.Locale;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class HelioKeys {
    private static final String ALIAS = "ColmiRingVRCBridge.Helio";
    private static final String STORE = "AndroidKeyStore";

    private static SharedPreferences records(Context context) {
        return context.getSharedPreferences("helio_keys", Context.MODE_PRIVATE);
    }

    private static synchronized SecretKey wrappingKey(boolean create) throws GeneralSecurityException, IOException {
        KeyStore store = KeyStore.getInstance(STORE);
        store.load(null);
        if (store.containsAlias(ALIAS)) return (SecretKey) store.getKey(ALIAS, null);
        if (!create) throw new GeneralSecurityException("Missing wrapping key");
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, STORE);
        generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .build());
        return generator.generateKey();
    }

    static byte[] load(Context context, String address) {
        String value = records(context).getString(address.toUpperCase(Locale.ROOT), null);
        if (value != null) {
            try {
                byte[] record = Base64.decode(value, Base64.NO_WRAP);
                if (record.length != 44) throw new GeneralSecurityException("Invalid key record");
                Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
                cipher.init(Cipher.DECRYPT_MODE, wrappingKey(false), new GCMParameterSpec(128, record, 0, 12));
                return cipher.doFinal(record, 12, record.length - 12);
            } catch (GeneralSecurityException | IOException | IllegalArgumentException ignored) { }
        }
        throw new IllegalStateException("Helio AuthKey を読み込めません。リングを選択して再入力してください。");
    }

    private static void save(Context context, String address, byte[] key) throws GeneralSecurityException, IOException {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, wrappingKey(true));
        byte[] iv = cipher.getIV(), encrypted = cipher.doFinal(key);
        if (iv.length != 12) throw new GeneralSecurityException("Invalid GCM IV");
        byte[] record = new byte[iv.length + encrypted.length];
        System.arraycopy(iv, 0, record, 0, iv.length);
        System.arraycopy(encrypted, 0, record, iv.length, encrypted.length);
        if (!records(context).edit().putString(address.toUpperCase(Locale.ROOT),
                Base64.encodeToString(record, Base64.NO_WRAP)).commit()) throw new IOException("Key storage failed");
    }

    static void prompt(Activity activity, String address, Runnable connect) {
        boolean saved = records(activity).contains(address.toUpperCase(Locale.ROOT));
        EditText input = new EditText(activity);
        input.setSingleLine();
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        input.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        AlertDialog dialog = new AlertDialog.Builder(activity).setTitle("Amazfit Helio Ring")
                .setMessage(address + "\n" + (saved ? "保存済みの AuthKey を変更する場合のみ入力してください。"
                        : "このリングの AuthKey を入力してください（16進32桁）。"))
                .setView(input).setPositiveButton("接続", null).setNegativeButton("キャンセル", null).create();
        dialog.setOnShowListener(event -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(view -> {
            String value = input.getText().toString();
            try {
                if (!saved || !value.isEmpty()) save(activity, address, HelioProtocol.parseKey(value));
            } catch (IllegalArgumentException ex) {
                input.setError(ex.getMessage());
                return;
            } catch (GeneralSecurityException | IOException ex) {
                input.setError("AuthKey を保存できませんでした。");
                return;
            }
            dialog.dismiss();
            connect.run();
        }));
        dialog.show();
    }

    private HelioKeys() {}
}
