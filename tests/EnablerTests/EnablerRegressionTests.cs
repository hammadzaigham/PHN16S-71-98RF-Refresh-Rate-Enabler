using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using Xunit;

public sealed class EnablerRegressionTests
{
    private static byte[] BuildStockEdid(byte minVrr = 60, byte maxVrr = 240)
    {
        var b0 = new byte[128];
        new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(b0, 0);
        b0[8] = 0x4C;
        b0[9] = 0x83;
        b0[10] = 0xAB;
        b0[11] = 0x41;
        b0[18] = 1;
        b0[19] = 4;
        b0[126] = 1;
        b0[127] = PanelEdid.BlockChecksum(b0, 0);

        // Native 2560x1600 @ 240 Hz Type VII timing (HTotal=2640, VTotal=1776, pclk=1125274 kHz)
        var t = new byte[20];
        int pclkMinus1 = 1125274 - 1;
        t[0] = (byte)(pclkMinus1 & 0xFF);
        t[1] = (byte)((pclkMinus1 >> 8) & 0xFF);
        t[2] = (byte)((pclkMinus1 >> 16) & 0xFF);
        t[3] = 0x80; // preferred
        void Write16(int idx, int val)
        {
            t[idx] = (byte)(val & 0xFF);
            t[idx + 1] = (byte)((val >> 8) & 0xFF);
        }
        Write16(4, 2560 - 1);
        Write16(6, 80 - 1);
        Write16(8, 8 - 1);
        Write16(10, 32 - 1);
        Write16(12, 1600 - 1);
        Write16(14, 176 - 1);
        Write16(16, 8 - 1);
        Write16(18, 8 - 1);

        var b1 = new byte[128];
        b1[0] = 0x70;
        b1[1] = 0x20;
        b1[3] = 0x02; // product type
        b1[4] = 0x00;

        int pos = 5;
        void AddBlock(byte[] blk)
        {
            blk.CopyTo(b1, pos);
            pos += blk.Length;
        }
        AddBlock(new byte[] { 0x20, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00 });
        AddBlock(new byte[] { 0x21, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00 });
        AddBlock(new byte[] { 0x26, 0x00, 0x09, 0x04, 0, 0, 0, 0, 0, 0, 0, 0 });
        var b22 = new byte[23];
        b22[0] = 0x22;
        b22[1] = 0x00;
        b22[2] = 20;
        t.CopyTo(b22, 3);
        AddBlock(b22);
        AddBlock(new byte[] { 0x81, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00 });
        AddBlock(new byte[] { 0x2B, 0x00, 0x06, 0x00, 0x00, minVrr, maxVrr, 0x00, 0x00 });

        b1[2] = (byte)(pos - 5);
        int didSum = 0;
        for (int i = 1; i <= pos; i++)
            didSum += b1[i];
        // For non-121 sections, DisplayID checksum is at index 5 + payloadLen = pos
        b1[pos] = (byte)((256 - (didSum & 0xFF)) & 0xFF);
        b1[127] = PanelEdid.BlockChecksum(b1, 0);

        return b0.Concat(b1).ToArray();
    }

    [Fact]
    public void BuildOverride_ProducesValidFourBlockEdid_AndPreservesZeroedDescriptors()
    {
        byte[] stock = BuildStockEdid();
        var parsed = PanelEdid.Parse(stock);
        Assert.Null(parsed.Error);

        var descriptors = new List<byte[]>();
        foreach (int hz in Program.StagedRates)
        {
            Assert.True(parsed.TryBuild(hz, out byte[] d, out _));
            descriptors.Add(d);
        }

        PanelEdid.BuildOverride(stock, descriptors, out byte[] b0, out byte[] b1, out byte[][] extras, patchNvidiaAdaptiveSync: false);
        PanelEdid.ValidateOverrideBlocks(b0, b1, extras);

        Assert.Equal(2, extras.Length);
        Assert.Equal(3, b0[126]);
        Assert.All(b0[54..72], b => Assert.Equal(0, b));
        Assert.All(b0[90..108], b => Assert.Equal(0, b));
    }

    [Fact]
    public void BuildOverride_PatchesNvidiaAdaptiveSyncRangeTo48_240HzOnlyWhenRequested()
    {
        byte[] stock = BuildStockEdid(minVrr: 60, maxVrr: 240);
        var parsed = PanelEdid.Parse(stock);
        var descriptors = Program.StagedRates.Select(hz =>
        {
            Assert.True(parsed.TryBuild(hz, out byte[] d, out _));
            return d;
        }).ToList();

        PanelEdid.BuildOverride(stock, descriptors, out _, out byte[] intelB1, out _, patchNvidiaAdaptiveSync: false);
        PanelEdid.BuildOverride(stock, descriptors, out _, out byte[] nvidiaB1, out _, patchNvidiaAdaptiveSync: true);

        byte[] intel2B = FindTag(intelB1, 0x2B);
        byte[] nvidia2B = FindTag(nvidiaB1, 0x2B);

        Assert.Equal(60, intel2B[5]);
        Assert.Equal(48, nvidia2B[5]);
        Assert.Equal(240, nvidia2B[6]);
    }

    [Fact]
    public void ValidateOverrideBlocks_RejectsCorruptedChecksum()
    {
        byte[] stock = BuildStockEdid();
        var parsed = PanelEdid.Parse(stock);
        var descriptors = Program.StagedRates.Select(hz =>
        {
            Assert.True(parsed.TryBuild(hz, out byte[] d, out _));
            return d;
        }).ToList();

        PanelEdid.BuildOverride(stock, descriptors, out byte[] b0, out byte[] b1, out byte[][] extras, patchNvidiaAdaptiveSync: true);
        extras[0][10] ^= 0xFF;

        Assert.Throws<InvalidOperationException>(() => PanelEdid.ValidateOverrideBlocks(b0, b1, extras));
    }

    [Fact]
    public void IsInternalPanelMdsId_AcceptsOnlyKnownInternalPanels()
    {
        Assert.True(Program.IsInternalPanelMdsId("SDC41AB0_00_07E7_FE"));
        Assert.True(Program.IsInternalPanelMdsId("SDC41790_00_07E7_FC"));
        Assert.True(Program.IsInternalPanelMdsId("SAM100A0_00_07E7_FE"));

        Assert.False(Program.IsInternalPanelMdsId("DEL41230_00_07E7_FE"));
        Assert.False(Program.IsInternalPanelMdsId("SAM70000_00_07E7_FE"));
        Assert.False(Program.IsInternalPanelMdsId("GSM5B090_00_07E7_FE"));
    }

    [Fact]
    public void BackupAndRestoreRegistryValue_RestoresExistingAndDeletesMissingValues()
    {
        string testSubkey = @"Software\PHN16S_Enabler_UnitTest_" + Guid.NewGuid().ToString("N");
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(testSubkey);
            key.SetValue("ExistingMulti", new[] { "OLD-GUID" }, RegistryValueKind.MultiString);

            Program.BackupAndSetRegistryValue(key, "ExistingMulti", new[] { "NEW-GUID" }, RegistryValueKind.MultiString);
            Program.BackupAndSetRegistryValue(key, "AddedDword", 1, RegistryValueKind.DWord);

            Assert.Equal(new[] { "NEW-GUID" }, key.GetValue("ExistingMulti") as string[]);
            Assert.Equal(1, key.GetValue("AddedDword"));

            Assert.True(Program.RestoreRegistryValue(key, "ExistingMulti"));
            Assert.True(Program.RestoreRegistryValue(key, "AddedDword"));

            Assert.Equal(new[] { "OLD-GUID" }, key.GetValue("ExistingMulti") as string[]);
            Assert.Null(key.GetValue("AddedDword"));
            Assert.Null(key.GetValue("ExistingMulti_PreEnabler"));
            Assert.Null(key.GetValue("ExistingMulti_PreEnabler_Exists"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testSubkey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void IsDevNodeHealthy_RequiresZeroRc_DnStarted_AndZeroProblem()
    {
        const uint DnStarted = 0x00000008;
        Assert.True(DriverRestart.IsDevNodeHealthy(0, DnStarted, 0));
        Assert.False(DriverRestart.IsDevNodeHealthy(1, DnStarted, 0));
        Assert.False(DriverRestart.IsDevNodeHealthy(0, 0, 0));
        Assert.False(DriverRestart.IsDevNodeHealthy(0, DnStarted, 22));
    }

    private static byte[] FindTag(byte[] block, byte targetTag)
    {
        int offset = 5;
        int end = Math.Min(5 + block[2], 126);
        while (offset + 3 <= end)
        {
            byte tag = block[offset];
            int len = block[offset + 2];
            if (tag == targetTag)
                return block[offset..(offset + 3 + len)];
            offset += 3 + len;
        }
        throw new InvalidOperationException($"Tag 0x{targetTag:X2} not found.");
    }
}
