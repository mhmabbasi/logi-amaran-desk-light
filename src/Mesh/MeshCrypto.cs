namespace Loupedeck.DeskLightPlugin.Mesh
{
    using System;
    using System.Security.Cryptography;
    using System.Text;

    // Bluetooth Mesh crypto + PDU building/parsing (Mesh Profile spec 1.0, §3.8).
    // Ported from wesbos/amaran-BLE-control (src/mesh-controller.ts), which is
    // verified against real amaran lights.
    internal static class MeshCrypto
    {
        public const Byte ProxyTypeNetwork = 0x00;
        public const Byte ProxyTypeBeacon = 0x01;
        public const Byte ProxyTypeConfig = 0x02;
        public const Int32 DefaultTtl = 10;

        public static Byte[] AesEcb(Byte[] key, Byte[] block)
        {
            using var aes = Aes.Create();
            aes.Key = key;
            return aes.EncryptEcb(block, PaddingMode.None);
        }

        public static Byte[] AesCmac(Byte[] key, Byte[] msg)
        {
            var l = AesEcb(key, new Byte[16]);
            var k1 = ShiftLeft(l, (l[0] & 0x80) != 0);
            var k2 = ShiftLeft(k1, (k1[0] & 0x80) != 0);

            var n = Math.Max(1, (msg.Length + 15) / 16);
            var lastComplete = msg.Length > 0 && msg.Length % 16 == 0;
            var x = new Byte[16];
            for (var i = 0; i < n - 1; i++)
            {
                for (var j = 0; j < 16; j++)
                {
                    x[j] ^= msg[i * 16 + j];
                }

                x = AesEcb(key, x);
            }

            var last = new Byte[16];
            if (lastComplete)
            {
                Array.Copy(msg, (n - 1) * 16, last, 0, 16);
                for (var j = 0; j < 16; j++)
                {
                    last[j] ^= k1[j];
                }
            }
            else
            {
                var rem = msg.Length % 16;
                Array.Copy(msg, (n - 1) * 16, last, 0, rem);
                last[rem] = 0x80;
                for (var j = 0; j < 16; j++)
                {
                    last[j] ^= k2[j];
                }
            }

            for (var j = 0; j < 16; j++)
            {
                x[j] ^= last[j];
            }

            return AesEcb(key, x);
        }

        private static Byte[] ShiftLeft(Byte[] b, Boolean xor)
        {
            var o = new Byte[16];
            var carry = 0;
            for (var i = 15; i >= 0; i--)
            {
                o[i] = (Byte)((b[i] << 1) | carry);
                carry = (b[i] & 0x80) != 0 ? 1 : 0;
            }

            if (xor)
            {
                o[15] ^= 0x87;
            }

            return o;
        }

        private static Byte[] S1(String s) => AesCmac(new Byte[16], Encoding.ASCII.GetBytes(s));

        public static (Byte Nid, Byte[] EncKey, Byte[] PrivKey) K2(Byte[] netKey)
        {
            var t = AesCmac(S1("smk2"), netKey);
            var t1 = AesCmac(t, new Byte[] { 0x00, 0x01 });
            var t2 = AesCmac(t, Concat(t1, new Byte[] { 0x00, 0x02 }));
            var t3 = AesCmac(t, Concat(t2, new Byte[] { 0x00, 0x03 }));
            return ((Byte)(t1[15] & 0x7f), t2, t3);
        }

        public static Byte K4(Byte[] appKey)
        {
            var t = AesCmac(S1("smk4"), appKey);
            return (Byte)(AesCmac(t, new Byte[] { 0x69, 0x64, 0x36, 0x01 })[15] & 0x3f);
        }

        public static Byte[] CcmEncrypt(Byte[] key, Byte[] nonce, Byte[] plain, Int32 micLen)
        {
            using var ccm = new AesCcm(key);
            var ct = new Byte[plain.Length];
            var tag = new Byte[micLen];
            ccm.Encrypt(nonce, plain, ct, tag);
            return Concat(ct, tag);
        }

        public static Byte[] CcmDecrypt(Byte[] key, Byte[] nonce, Byte[] cipherAndMic, Int32 micLen)
        {
            if (cipherAndMic.Length < micLen)
            {
                return null;
            }

            using var ccm = new AesCcm(key);
            var ctLen = cipherAndMic.Length - micLen;
            var plain = new Byte[ctLen];
            try
            {
                ccm.Decrypt(nonce, cipherAndMic.AsSpan(0, ctLen), cipherAndMic.AsSpan(ctLen), plain);
                return plain;
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static Byte[] Nonce(Byte type, Byte b1, UInt32 seq, UInt16 src, UInt16 dst, UInt32 iv) => new Byte[]
        {
            type, b1,
            (Byte)(seq >> 16), (Byte)(seq >> 8), (Byte)seq,
            (Byte)(src >> 8), (Byte)src,
            (Byte)(dst >> 8), (Byte)dst,
            (Byte)(iv >> 24), (Byte)(iv >> 16), (Byte)(iv >> 8), (Byte)iv,
        };

        private static Byte[] NetNonce(Int32 ctl, Int32 ttl, UInt32 seq, UInt16 src, UInt32 iv) =>
            Nonce(0x00, (Byte)((ctl << 7) | (ttl & 0x7f)), seq, src, 0, iv);

        private static Byte[] AppNonce(UInt32 seq, UInt16 src, UInt16 dst, UInt32 iv) => Nonce(0x01, 0x00, seq, src, dst, iv);

        private static Byte[] ProxyNonce(UInt32 seq, UInt16 src, UInt32 iv) => Nonce(0x03, 0x00, seq, src, 0, iv);

        private static Byte[] Pecb(Byte[] privKey, UInt32 iv, ReadOnlySpan<Byte> random7)
        {
            var input = new Byte[16];
            input[5] = (Byte)(iv >> 24);
            input[6] = (Byte)(iv >> 16);
            input[7] = (Byte)(iv >> 8);
            input[8] = (Byte)iv;
            random7.Slice(0, 7).CopyTo(input.AsSpan(9));
            return AesEcb(privKey, input);
        }

        private static Byte[] NetworkPdu(MeshKeys k, Int32 ctl, Int32 ttl, UInt32 seq, UInt16 src, UInt32 iv, Byte[] encrypted)
        {
            var pecb = Pecb(k.PrivKey, iv, encrypted);
            var hdr = new Byte[] { (Byte)((ctl << 7) | (ttl & 0x7f)), (Byte)(seq >> 16), (Byte)(seq >> 8), (Byte)seq, (Byte)(src >> 8), (Byte)src };
            var pdu = new Byte[1 + 6 + encrypted.Length];
            pdu[0] = (Byte)(((iv & 1) << 7) | (k.Nid & 0x7fu));
            for (var i = 0; i < 6; i++)
            {
                pdu[1 + i] = (Byte)(hdr[i] ^ pecb[i]);
            }

            encrypted.CopyTo(pdu, 7);
            return pdu;
        }

        // Access message → complete proxy PDU (type Network). Returns the bytes to write to 0x2ADD (before SAR).
        public static Byte[] BuildAccessProxyPdu(MeshKeys k, UInt32 seq, UInt16 src, UInt16 dst, UInt32 iv, Byte opcode, Byte[] parameters)
        {
            var access = Concat(new[] { opcode }, parameters);
            var upper = CcmEncrypt(k.AppKey, AppNonce(seq, src, dst, iv), access, 4);
            var lower = Concat(new[] { (Byte)(0x40 | (k.Aid & 0x3f)) }, upper);
            var netPayload = Concat(new[] { (Byte)(dst >> 8), (Byte)dst }, lower);
            var enc = CcmEncrypt(k.EncKey, NetNonce(0, DefaultTtl, seq, src, iv), netPayload, 4);
            return Concat(new[] { ProxyTypeNetwork }, NetworkPdu(k, 0, DefaultTtl, seq, src, iv, enc));
        }

        // Proxy configuration message (Set Filter Type, Add Addresses ...).
        public static Byte[] BuildProxyConfigPdu(MeshKeys k, UInt32 seq, UInt16 src, UInt32 iv, Byte opcode, Byte[] parameters)
        {
            var netPayload = Concat(new Byte[] { 0x00, 0x00, (Byte)(opcode & 0x7f) }, parameters);
            var enc = CcmEncrypt(k.EncKey, ProxyNonce(seq, src, iv), netPayload, 4);
            return Concat(new[] { ProxyTypeConfig }, NetworkPdu(k, 1, 0, seq, src, iv, enc));
        }

        // Network PDU (without proxy header) → decrypted access PDU, or null if not ours / not an unsegmented AppKey message.
        public static Byte[] TryDecryptAccess(MeshKeys k, Byte[] net, UInt32 iv, out UInt16 src, out UInt16 dst)
        {
            src = 0;
            dst = 0;
            if (net.Length < 1 + 6 + 2 + 1 + 4 || (net[0] & 0x7f) != k.Nid)
            {
                return null;
            }

            // Account for an IV update in progress: IVI bit tells which index the sender used.
            var ivi = (UInt32)(net[0] >> 7);
            var useIv = ((iv & 1) == ivi) ? iv : (iv > 0 ? iv - 1 : iv);

            var enc = net.AsSpan(7).ToArray();
            var pecb = Pecb(k.PrivKey, useIv, enc);
            var hdr = new Byte[6];
            for (var i = 0; i < 6; i++)
            {
                hdr[i] = (Byte)(net[1 + i] ^ pecb[i]);
            }

            var ctl = hdr[0] >> 7;
            var ttl = hdr[0] & 0x7f;
            var seq = (UInt32)((hdr[1] << 16) | (hdr[2] << 8) | hdr[3]);
            src = (UInt16)((hdr[4] << 8) | hdr[5]);
            if (ctl != 0)
            {
                return null;
            }

            var payload = CcmDecrypt(k.EncKey, NetNonce(0, ttl, seq, src, useIv), enc, 4);
            if (payload == null || payload.Length < 3)
            {
                return null;
            }

            dst = (UInt16)((payload[0] << 8) | payload[1]);
            var lower0 = payload[2];
            var seg = (lower0 & 0x80) != 0;
            var akf = (lower0 & 0x40) != 0;
            if (seg || !akf || (lower0 & 0x3f) != k.Aid)
            {
                return null;
            }

            return CcmDecrypt(k.AppKey, AppNonce(seq, src, dst, useIv), payload.AsSpan(3).ToArray(), 4);
        }

        public static Byte[] Concat(Byte[] a, Byte[] b)
        {
            var r = new Byte[a.Length + b.Length];
            a.CopyTo(r, 0);
            b.CopyTo(r, a.Length);
            return r;
        }

        public static Byte[] FromHex(String hex) => Convert.FromHexString(hex.Replace(":", "").Replace(" ", "").Trim());
    }

    internal sealed class MeshKeys
    {
        public Byte[] AppKey { get; }
        public Byte Nid { get; }
        public Byte[] EncKey { get; }
        public Byte[] PrivKey { get; }
        public Byte Aid { get; }

        public MeshKeys(String netKeyHex, String appKeyHex)
        {
            var net = MeshCrypto.FromHex(netKeyHex);
            this.AppKey = MeshCrypto.FromHex(appKeyHex);
            (this.Nid, this.EncKey, this.PrivKey) = MeshCrypto.K2(net);
            this.Aid = MeshCrypto.K4(this.AppKey);
        }
    }
}
