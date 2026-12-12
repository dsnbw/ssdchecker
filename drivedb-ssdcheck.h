/*
 * drivedb-ssdcheck.h - SSDCheck additions to the smartmontools drive database.
 * Loaded with "-B drivedb.h -B +drivedb-ssdcheck.h": these entries are searched before the built-in ones.
 * Only attribute meanings established by measurement on a real drive are named here; everything else keeps
 * smartctl's default name. Each entry records how it was verified.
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
}
