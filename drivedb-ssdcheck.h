/*
 * drivedb-ssdcheck.h - SSDCheck additions to the smartmontools drive database.
 * Loaded with "-B drivedb.h -B +drivedb-ssdcheck.h": these entries are searched before the built-in ones.
 * Entries marked "[SSDCheck verified]" were measured directly on real hardware; other entries are curated
 * from vendor/controller specifications and remain subject to SSDCheck's runtime plausibility checks.
 */
{ "TEAMGROUP T253 SATA SSD (Yeestor YS9085) [SSDCheck verified]",
  // TEAM T253256GB / HT3C09B7, vendor log 0xA0 = "YS9085N8.00.00.85.576". Not in drivedb (master, 2026-12-12).
  // Verified 2026-12-12 by raw reads, 1 GiB, 10 GiB and 40 GiB write-through files, delete + TRIM:
  //  241/242 = host writes/reads in 32 MiB steps (standard Device Statistics 1:24/1:40 = these x 65536 sectors exactly)
  //  161 = blocks holding valid data (~10 MB each): +4096 per 40 GiB stored, back after delete + TRIM
  //  165/166/167 = max/min/average NAND erase count (167: 6 -> 7 after 40 GiB, min <= avg <= max)
  //  169 = remaining lifetime %, 100 with average 7 erases; 168 (rated erase count) reads 0 = not reported
  // Device Statistics 7:8 "Percentage Used" on this firmware is the occupied share (161 / total blocks), NOT wear:
  // 62 -> 65 after storing 10 GiB, back to 62 after delete + TRIM.
  "TEAM T253(120|128|240|256|480|512)GB|TEAM T253[12]TB",
  "HT3C.*", "",
  "-v 161,raw48,Valid_Data_Block_Cnt "
  "-v 165,raw48,Max_Erase_Count "
  "-v 166,raw48,Min_Erase_Count "
  "-v 167,raw48,Average_Erase_Count "
  "-v 168,raw48,Max_Erase_Count_of_Spec "
  "-v 169,raw48,Remaining_Lifetime_Perc "
  "-v 241,raw48,Host_Writes_32MiB "
  "-v 242,raw48,Host_Reads_32MiB "
},
{ "LiteOn/SSSTC CV8 HP OEM SATA SSD [SSDCheck verified]",
  // LITEON CV8-CE256-HP / V8C1. Not in smartmontools 7.5 drivedb.h.
  // Verified 2026-12-14 by two independent >1 GiB uncached reads (FILE_FLAG_NO_BUFFERING on uncompressed files):
  //  1026.29 MiB -> attr 242 +64 (16.036 MiB/unit); 1098.53 MiB -> attr 242 +69 (15.921 MiB/unit) => 16 MiB steps.
  //  Firmware copies raw 16 MiB counters directly into Device Statistics 1:24/1:40 (instead of 512 B sectors),
  //  and writes remaining life % (84) into Device Statistics 7:8 instead of percentage used (16).
  //  173 (avg erase = 325, VALUE 84) + 201 (remaining P/E = 1675, VALUE 84) = 2000 rated P/E cycles (83.75% left).
  "LITEON CV8-(CE|8E)(128|256|512)-HP",
  "", "",
  "-v 171,raw48,Program_Fail_Count "
  "-v 172,raw48,Erase_Fail_Count "
  "-v 173,raw48,Average_Erase_Count "
  "-v 174,raw48,Unexpect_Power_Loss_Ct "
  "-v 176,raw48,Unused_Rsvd_Blk_Cnt_Tot "
  "-v 183,raw48,SATA_Downshift_Count "
  "-v 201,raw48,Percent_Lifetime_Remain "
  "-v 241,raw48,Host_Writes_16MiB "
  "-v 242,raw48,Host_Reads_16MiB "
  "-v 243,raw48,NAND_Writes_16MiB "
},
{ "Colorful SL500 SATA SSD (Silicon Motion) [SSDCheck verified]",
  // Colorful SL500 512GB / S1127B0. Not in smartmontools 7.5 drivedb.h.
  // Verified 2026-12-11 & 2026-12-14 by modular congruence (32-bit Device Statistics wrap) and raw reads:
  //  241/242 = host writes/reads in 32 MiB steps; 165/166/167 = max/min/avg erase (549/10/139);
  //  168 = rated erase count (5050); 169 = remaining lifetime % (98, matching 139/5050 = 2.75% and DevStat 7:8 = 2%).
  "Colorful  ?SL500 ((120|128|160|240|256|320|480|512|960|1000|1024)GB|[12]TB)",
  "", "",
  "-v 160,raw48,Uncorrectable_Error_Cnt "
  "-v 161,raw48,Valid_Spare_Block_Cnt "
  "-v 163,raw48,Initial_Bad_Block_Cnt "
  "-v 164,raw48,Total_Erase_Count "
  "-v 165,raw48,Max_Erase_Count "
  "-v 166,raw48,Min_Erase_Count "
  "-v 167,raw48,Average_Erase_Count "
  "-v 168,raw48,Max_Erase_Count_of_Spec "
  "-v 169,raw48,Remaining_Lifetime_Perc "
  "-v 241,raw48,Host_Writes_32MiB "
  "-v 242,raw48,Host_Reads_32MiB "
  "-v 245,raw48,Flash_Writes_32MiB "
},
{ "LiteOn/SSSTC CV8/CVB/ER2 SATA SSDs",
  "(LITEON|SSSTC) (CV8|CVB|ER2)-.*",
  "", "",
  "-v 170,raw48,Available_Reservd_Space "
  "-v 171,raw48,Program_Fail_Count "
  "-v 172,raw48,Erase_Fail_Count "
  "-v 173,raw48,Average_Erase_Count "
  "-v 174,raw48,Unexpect_Power_Loss_Ct "
  "-v 183,raw48,SATA_Downshift_Count "
  "-v 231,raw48,SSD_Life_Left "
  "-v 232,raw48,Available_Reservd_Space "
  "-v 233,raw48,NAND_Writes_GiB "
  "-v 243,raw48,NAND_Writes_GiB "
},
{ "LiteOn/SSSTC CVC SATA SSDs",
  "(LITEON|SSSTC) CVC-.*",
  "", "",
  "-v 170,raw48,Grown_Bad_Block_Count "
  "-v 171,raw48,Program_Fail_Count "
  "-v 172,raw48,Erase_Fail_Count "
  "-v 173,raw48,Average_Erase_Count "
  "-v 174,raw48,Unexpect_Power_Loss_Ct "
  "-v 183,raw48,SATA_Downshift_Count "
  "-v 189,raw48,Max_Erase_Count "
  "-v 191,raw48,Min_Erase_Count "
  "-v 202,raw48,Percent_Lifetime_Remain "
  "-v 232,raw48,Available_Reservd_Space "
  "-v 233,raw48,NAND_Writes_GiB "
  "-v 241,raw48,Host_Writes_GiB "
  "-v 242,raw48,Host_Reads_GiB "
},
{ "SanDisk HP OEM SATA SSDs",
  "SanDisk SD[789][A-Z0-9]+-[0-9]+G-1006.*",
  "", "",
  "-v 170,raw48,Reserve_Block_Count "
  "-v 171,raw48,Program_Fail_Count "
  "-v 172,raw48,Erase_Fail_Count "
  "-v 173,raw48,Wear_Leveling_Count "
  "-v 174,raw48,Unexpect_Power_Loss_Ct "
  "-v 176,raw48,Unused_Rsvd_Blk_Cnt_Tot "
  "-v 183,raw48,SATA_Downshift_Count "
  "-v 201,raw48,Percent_Lifetime_Remain "
  "-v 230,raw48,Media_Wearout_Indicator "
  "-v 241,raw48,Host_Writes_16MiB "
  "-v 242,raw48,Host_Reads_16MiB "
  "-v 249,raw48,TLC_NAND_GB_Writes "
},
{ "KIOXIA EXCERIA SATA SSDs",
  "KIOXIA-EXCERIA SATA SSD",
  "", "",
  "-v 167,raw48,SSD_Protect_Mode "
  "-v 168,raw48,SATA_PHY_Error_Count "
  "-v 169,raw48,Bad_Block_Count "
  "-v 173,raw48,Average_Erase_Count "
  "-v 192,raw48,Unexpect_Power_Loss_Ct "
  "-v 241,raw48,Host_Writes_32MiB "
  "-v 242,raw48,Host_Reads_32MiB "
}
