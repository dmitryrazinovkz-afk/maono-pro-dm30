// DM30 MCU 1.2.9 ONLY. Offline patch source; never performs device I/O itself.
// Hook: replace dispatch-table word at 0x08008BC4 (opcode 0, stock BX LR).
// ABI: r0=normalized opcode, r1=payload pointer, r2=payload length.
// Returns: 0=reject, 1=frame committed, 2=capabilities reply, 3=disabled.
// Preserves r4-r8, SP, PRIMASK and all VFP registers. APSR/LR may change.
// All validation precedes any custom-state store. Stack scratch is permitted.
// Hard bounds: route 0; opcode 0; payload 6 or 26 bytes; fixed 18-byte RGB.
// Stock parser permits a high-bit checksum bypass. Both the parser's expected
// checksum and an independently recomputed normalized checksum are required.

dm30_protocol_handler:
push.w {r4-r8, lr}
mov r4, r1
mov r5, r2
cmp r0, #0
bne.w dm30_protocol_reject
cmp r5, #6
beq dm30_protocol_length_ok
cmp r5, #26
bne.w dm30_protocol_reject
dm30_protocol_length_ok:
ldr r6, =0x200002dc
ldr r3, [r6, #8]
cmp r3, r4
bne.w dm30_protocol_reject
ldrh r3, [r6, #14]
adds r0, r5, #7
cmp r3, r0
bne.w dm30_protocol_reject
ldrb r3, [r6]
cmp r3, #0xc4
bne.w dm30_protocol_reject
ldrb r3, [r6, #1]
cmp r3, r0
bne.w dm30_protocol_reject
ldrb r3, [r6, #2]
cmp r3, #0
bne.w dm30_protocol_reject
ldrb r3, [r6, #3]
cmp r3, #0
bne.w dm30_protocol_reject
ldrb r3, [r6, #4]
cmp r3, #0
bne.w dm30_protocol_reject
ldr r3, =0x200002d8
ldr r3, [r3]
ldrh r0, [r6, #12]
cmp r0, r3
bne.w dm30_protocol_reject

// Independently checksum exact C4 header + payload, excluding trailing sum.
adds r0, r5, #7
add.w r0, r0, #0xc4
movs r3, #0
dm30_protocol_sum_loop:
ldrb.w r12, [r4, r3]
add r0, r12
adds r3, r3, #1
cmp r3, r5
blo dm30_protocol_sum_loop
rsbs r0, r0, #0
uxth r0, r0
ldrh r3, [r6, #12]
cmp r0, r3
bne.w dm30_protocol_reject

ldrb r0, [r4]
cmp r0, #0x44
bne.w dm30_protocol_reject
ldrb r0, [r4, #1]
cmp r0, #0x52
bne.w dm30_protocol_reject
ldrb r0, [r4, #2]
cmp r0, #0x47
bne.w dm30_protocol_reject
ldrb r0, [r4, #3]
cmp r0, #0x42
bne.w dm30_protocol_reject
ldrb r0, [r4, #4]
cmp r0, #1
bne.w dm30_protocol_reject
ldrb r0, [r4, #5]
cmp r0, #0
beq dm30_protocol_capabilities
cmp r0, #2
beq dm30_protocol_disable
cmp r0, #1
bne.w dm30_protocol_reject
cmp r5, #26
bne.w dm30_protocol_reject
ldrb r0, [r4, #6]
cmp r0, #8
bne.w dm30_protocol_reject
ldrb r0, [r4, #7]
cmp r0, #6
bne.w dm30_protocol_reject

// Commit one complete RGB frame and its volatile mode under a short IRQ lock.
// LED wrapper also snapshots its input under a short IRQ lock.
ldr r7, =0x20001ba8
// Keystone's ARM backend rejects PRIMASK names; exact ARMv7-M encoding follows.
.byte 0xef,0xf3,0x10,0x88 // mrs r8, primask
cpsid i
movs r3, #0
add.w r6, r7, #16
add.w r4, r4, #8
dm30_protocol_copy_loop:
ldrb r0, [r4, r3]
strb r0, [r6, r3]
adds r3, r3, #1
cmp r3, #18
blo dm30_protocol_copy_loop
ldr r0, =0x31524344
ldr r1, [r7]
cmp r1, r0
beq dm30_protocol_existing_generation
movs r1, #0
b dm30_protocol_generation_ready
dm30_protocol_existing_generation:
ldr r1, [r7, #4]
dm30_protocol_generation_ready:
adds r1, r1, #1
str r1, [r7, #4]
ldr r2, =0x20001bcc
ldr r2, [r2]
str r2, [r7, #8]
str r0, [r7]
dmb sy
movs r0, #8
str r0, [r7, #12]
dmb sy
.byte 0x88,0xf3,0x10,0x88 // msr primask, r8
movs r0, #1
pop.w {r4-r8, pc}

dm30_protocol_disable:
cmp r5, #6
bne dm30_protocol_reject
ldr r7, =0x20001ba8
.byte 0xef,0xf3,0x10,0x88 // mrs r8, primask
cpsid i
movs r0, #0
str r0, [r7, #12]
dmb sy
.byte 0x88,0xf3,0x10,0x88 // msr primask, r8
movs r0, #3
pop.w {r4-r8, pc}

dm30_protocol_capabilities:
cmp r5, #6
bne dm30_protocol_reject
movs r0, #0
adr r1, dm30_capability_payload
movs r2, #16
ldr r3, =0x08003d9d
blx r3
movs r0, #2
pop.w {r4-r8, pc}

dm30_protocol_reject:
movs r0, #0
pop.w {r4-r8, pc}

// DRGB, v1, CAPS_REPLY, mode8, sixLEDs, flags7, max30fps,
// sourceMCU1.2.9, patchRevision1, TTL1000ticks (~1s compiled timebase).
.balign 4
dm30_capability_payload:
.byte 0x44,0x52,0x47,0x42,0x01,0x80,0x08,0x06
.byte 0x07,0x1e,0x01,0x02,0x09,0x01,0xe8,0x03
