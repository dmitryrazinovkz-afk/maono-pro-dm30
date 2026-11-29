// OFFLINE diagnostic candidate. Hash-locked DM30 MCU 1.2.9 only.
// v1 requests and CAPS wire bytes remain unchanged. v2 is explicit opt-in.
// No peripheral, flash, NVM, clock, vector or audio code is changed.
// Stack: 36 bytes saved registers + 100 bounded scratch = 136 bytes.
// scratch[0..33] request snapshot; [40..95] STATUS reply.

dm30_protocol_handler:
push.w {r4-r11, lr}
sub sp, sp, #100
mov r4, r1
mov r5, r2
cmp r0, #0
bne.w diag_reject
cmp r5, #6
beq diag_length_ok
cmp r5, #8
beq diag_length_ok
cmp r5, #26
beq diag_length_ok
cmp r5, #34
bne.w diag_reject
diag_length_ok:
ldr r6, =0x200002dc
ldr r3, [r6, #8]
cmp r3, r4
bne.w diag_reject
ldrh r3, [r6, #14]
adds r0, r5, #7
cmp r3, r0
bne.w diag_reject
ldrb r3, [r6]
cmp r3, #0xc4
bne.w diag_reject
ldrb r3, [r6, #1]
cmp r3, r0
bne.w diag_reject
ldrb r3, [r6, #2]
cmp r3, #0
bne.w diag_reject
ldrb r3, [r6, #3]
cmp r3, #0
bne.w diag_reject
ldrb r3, [r6, #4]
cmp r3, #0
bne.w diag_reject
ldr r3, =0x200002d8
ldr r3, [r3]
ldrh r0, [r6, #12]
cmp r0, r3
bne.w diag_reject
mov r9, r0

// The shared parser currently dispatches from the main loop. Snapshot the
// bounded request before either checksum validation or state modification.
movs r3, #0
mov r6, sp
diag_snapshot_request:
ldrb r0, [r4, r3]
strb r0, [r6, r3]
adds r3, r3, #1
cmp r3, r5
blo diag_snapshot_request
mov r4, sp

// Independently validate the unchanged normalized outer C4 checksum.
adds r0, r5, #7
add.w r0, r0, #0xc4
movs r3, #0
diag_sum_loop:
ldrb r1, [r4, r3]
add r0, r1
adds r3, r3, #1
cmp r3, r5
blo diag_sum_loop
rsbs r0, r0, #0
uxth r0, r0
cmp r0, r9
bne.w diag_reject
ldr r0, [r4]
ldr r1, =0x42475244
cmp r0, r1
bne.w diag_reject
ldrb r0, [r4, #4]
cmp r0, #1
beq diag_v1
cmp r0, #2
beq diag_v2
b.w diag_reject

diag_v1:
ldrb r0, [r4, #5]
cmp r0, #0
beq.w diag_capabilities
cmp r0, #2
beq.w diag_disable
cmp r0, #1
bne.w diag_reject
cmp r5, #26
bne.w diag_reject
ldrb r0, [r4, #6]
cmp r0, #8
bne.w diag_reject
ldrb r0, [r4, #7]
cmp r0, #6
bne.w diag_reject
add.w r6, r4, #8
movs r11, #0
b.w diag_commit

diag_v2:
ldrb r0, [r4, #5]
cmp r0, #3
beq.w diag_status
cmp r0, #1
bne.w diag_reject
cmp r5, #34
bne.w diag_reject
ldrb r0, [r4, #6]
cmp r0, #8
bne.w diag_reject
ldrb r0, [r4, #7]
cmp r0, #6
bne.w diag_reject
mov r0, r4
movs r1, #30
bl diag_crc32
// CRC at byte30 is deliberately read bytewise; no unaligned word load.
ldrb r1, [r4, #30]
ldrb r2, [r4, #31]
orr.w r1, r1, r2, lsl #8
ldrb r2, [r4, #32]
orr.w r1, r1, r2, lsl #16
ldrb r2, [r4, #33]
orr.w r1, r1, r2, lsl #24
cmp r0, r1
bne.w diag_crc_reject
ldr r9, [r4, #8]
add.w r6, r4, #12
movs r11, #1

diag_commit:
ldr r7, =0x20001ba8
mrs r10, primask
cpsid i
movs r3, #0
add.w r4, r7, #16
diag_commit_copy:
ldrb r0, [r6, r3]
strb r0, [r4, r3]
adds r3, r3, #1
cmp r3, #18
blo diag_commit_copy
ldr r0, =0x31524344
ldr r1, [r7]
cmp r1, r0
beq diag_existing_generation
movs r1, #0
b diag_generation_ready
diag_existing_generation:
ldr r1, [r7, #4]
diag_generation_ready:
adds r1, r1, #1
str r1, [r7, #4]
ldr r2, [r7, #36]
str r2, [r7, #8]
str r0, [r7]
strb r11, [r7, #35]
cmp r11, #0
beq diag_sequence_ready
str r9, [r7, #56]
diag_sequence_ready:
dmb sy
movs r0, #8
str r0, [r7, #12]
dmb sy
msr primask, r10
movs r0, #1
b.w diag_return

diag_crc_reject:
// A failed v2 CRC only increments this volatile diagnostic counter.
ldr r7, =0x20001ba8
mrs r10, primask
cpsid i
ldr r0, [r7, #52]
adds r0, r0, #1
str r0, [r7, #52]
dmb sy
msr primask, r10
b.w diag_reject

diag_disable:
cmp r5, #6
bne.w diag_reject
ldr r7, =0x20001ba8
mrs r10, primask
cpsid i
movs r0, #0
str r0, [r7, #12]
ldrb r1, [r7, #35]
and.w r1, r1, #1
orr.w r1, r1, #0x20
strb r1, [r7, #35]
dmb sy
msr primask, r10
movs r0, #3
b.w diag_return

diag_capabilities:
cmp r5, #6
bne.w diag_reject
movs r0, #0
adr r1, dm30_capability_payload
movs r2, #16
ldr r3, =0x08003d9d
blx r3
movs r0, #2
b.w diag_return

diag_status:
cmp r5, #8
bne.w diag_reject
add.w r6, sp, #40
ldr r0, =0x42475244
str r0, [r6]
movs r0, #2
strb r0, [r6, #4]
movs r0, #0x83
strb r0, [r6, #5]
movs r0, #1
strb r0, [r6, #7]
ldrh r0, [r4, #6]
strh r0, [r6, #50]
ldr r7, =0x20001ba8
mrs r10, primask
cpsid i
// flags: 0magic,1active8,2busy,3lastframev2, highnibble stop reason.
ldrb r8, [r7, #35]
and.w r0, r8, #1
lsls r0, r0, #3
and.w r8, r8, #0xf0
orr.w r8, r8, r0
ldrb r0, [r7, #34]
cmp r0, #0
beq diag_status_not_busy
orr.w r8, r8, #4
diag_status_not_busy:
ldr r0, [r7]
ldr r1, =0x31524344
cmp r0, r1
bne diag_status_no_magic
orr.w r8, r8, #1
ldr r0, [r7, #12]
cmp r0, #8
bne diag_status_age
orr.w r8, r8, #2
diag_status_age:
ldr r0, [r7, #36]
ldr r1, [r7, #8]
subs r0, r0, r1
b diag_status_age_ready
diag_status_no_magic:
mov.w r0, #-1
diag_status_age_ready:
strb r8, [r6, #6]
add.w r1, r6, #12
bl diag_store_le32
add.w r0, r7, #4
add.w r1, r6, #8
movs r2, #4
bl diag_copy_bytes
add.w r0, r7, #48
add.w r1, r6, #16
movs r2, #16
bl diag_copy_bytes
// Capture actual six RGB slots, not requested RGB, under the same snapshot lock.
ldr r0, =0x200009b4
add.w r1, r6, #32
movs r2, #6
diag_status_pixel:
ldrb r3, [r0], #1
strb r3, [r1], #1
ldrb r3, [r0], #1
strb r3, [r1], #1
ldrb r3, [r0], #2
strb r3, [r1], #1
subs r2, r2, #1
bne diag_status_pixel
dmb sy
msr primask, r10
mov r0, r6
movs r1, #52
bl diag_crc32
str r0, [r6, #52]
movs r0, #0
mov r1, r6
movs r2, #56
ldr r3, =0x08003d9d
blx r3
movs r0, #4
b diag_return

diag_reject:
movs r0, #0
diag_return:
add sp, sp, #100
pop.w {r4-r11, pc}

// r0=value, r1=destination. Bytewise store supports unaligned STATUS fields.
diag_store_le32:
strb r0, [r1]
lsrs r0, r0, #8
strb r0, [r1, #1]
lsrs r0, r0, #8
strb r0, [r1, #2]
lsrs r0, r0, #8
strb r0, [r1, #3]
bx lr

// r0=source, r1=destination, r2=bounded count. Clobbers r3/r12 only.
diag_copy_bytes:
movs r3, #0
diag_copy_bytes_loop:
ldrb r12, [r0, r3]
strb r12, [r1, r3]
adds r3, r3, #1
cmp r3, r2
blo diag_copy_bytes_loop
bx lr

// IEEE CRC32, reflected polynomial EDB88320, initial/final XOR FFFFFFFF.
// No hardware CRC peripheral and no change to the existing MCU image CRC.
// r0=buffer, r1=byte count, r0=result; bounded caller lengths 30 or 52.
diag_crc32:
push {r4,r5,r6,lr}
mov r2, r0
mov r3, r1
mov.w r0, #-1
ldr r4, =0xedb88320
cmp r3, #0
beq diag_crc_done
diag_crc_byte:
ldrb r5, [r2], #1
eors r0, r5
movs r6, #8
diag_crc_bit:
lsrs r0, r0, #1
bcc diag_crc_no_xor
eors r0, r4
diag_crc_no_xor:
subs r6, r6, #1
bne diag_crc_bit
subs r3, r3, #1
bne diag_crc_byte
diag_crc_done:
mvns r0, r0
pop {r4,r5,r6,pc}

// EXACT old v1 CAPS payload, including protocolVersion1 and patchRevision1.
.balign 4
dm30_capability_payload:
.byte 0x44,0x52,0x47,0x42,0x01,0x80,0x08,0x06
.byte 0x07,0x1e,0x01,0x02,0x09,0x01,0xe8,0x03
