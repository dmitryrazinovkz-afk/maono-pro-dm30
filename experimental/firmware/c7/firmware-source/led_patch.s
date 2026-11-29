// SECTION led_entry
// Input exactly matches stock LED setter: r0 enabled, r1 preset, r2 brightness.
// Never stores a custom preset in persistent configuration.
push {r0,r1,r2,r3,r4,r5,r6,r7,lr}
sub sp, sp, #28
ldr r4, =CUSTOM_STATE
mrs r5, primask
cpsid i
ldr r3, [r4, #0]
ldr r6, =CUSTOM_MAGIC
cmp r3, r6
bne led_unlock_stock
ldr r3, [r4, #12]
cmp r3, #8
bne led_unlock_stock
cmp r0, #0
beq led_enable_cancel
ldr r6, [r4, #36]
ldr r7, [r4, #8]
subs r6, r6, r7
movw r7, #CUSTOM_TIMEOUT_TICKS
cmp r6, r7
bhs led_ttl_cancel
// A new accepted generation captures the unchanged stock fallback preset.
ldr r6, [r4, #4]
ldr r7, [r4, #44]
cmp r6, r7
bne led_capture_stock
ldr r7, [r4, #40]
cmp r7, r1
bne led_preset_cancel
b led_snapshot
led_capture_stock:
str r6, [r4, #44]
str r1, [r4, #40]
led_snapshot:
// Mark the short actual-framebuffer update; save the exact input generation.
ldr r6, [r4, #4]
str r6, [sp, #20]
movs r3, #1
strb r3, [r4, #34]
add r4, r4, #16
mov r6, sp
movs r7, #18
led_copy:
ldrb r3, [r4], #1
strb r3, [r6], #1
subs r7, r7, #1
bne led_copy
dmb sy
msr primask, r5
// Scale only the six RGB triples; status slots and padding are untouched.
cmp r2, #100
bls led_brightness_ok
movs r2, #100
led_brightness_ok:
mov r4, sp
ldr r5, =RING_RGB_START
movs r6, #6
movs r7, #100
led_pixel:
ldrb r0, [r4], #1
mul r0, r0, r2
udiv r0, r0, r7
strb r0, [r5], #1
ldrb r0, [r4], #1
mul r0, r0, r2
udiv r0, r0, r7
strb r0, [r5], #1
ldrb r0, [r4], #1
mul r0, r0, r2
udiv r0, r0, r7
strb r0, [r5], #1
adds r5, r5, #1
subs r6, r6, #1
bne led_pixel
// This records framebuffer preparation, not DMA completion or LED readback.
ldr r4, =CUSTOM_STATE
ldr r3, [sp, #20]
str r3, [r4, #60]
dmb sy
movs r3, #0
strb r3, [r4, #34]
dmb sy
add sp, sp, #28
pop {r0,r1,r2,r3,r4,r5,r6,r7,pc}
led_ttl_cancel:
// Count only an active mode8 TTL fallback, never explicit DISABLE/stop.
ldr r3, [r4, #48]
adds r3, r3, #1
str r3, [r4, #48]
movs r6, #0x10
b led_note_cancel
led_enable_cancel:
movs r6, #0x40
b led_note_cancel
led_preset_cancel:
movs r6, #0x50
led_note_cancel:
ldrb r3, [r4, #35]
and.w r3, r3, #1
orrs r3, r6
strb r3, [r4, #35]
led_cancel_stock:
movs r3, #0
str r3, [r4, #12]
dmb sy
led_unlock_stock:
msr primask, r5
add sp, sp, #28
pop {r0,r1,r2,r3,r4,r5,r6,r7,lr}
// Replay the exact overwritten prologue, then execute unchanged stock code.
push.w {r4,r5,r6,r7,r8,r9,lr}
b.w #0x08006ec8

// SECTION tick_entry
// Replaces the original timer callback; preserves its all-flags store.
// Only r0/r1 were clobbered by the stock callback. No added stack usage.
ldr r1, =CUSTOM_STATE
ldr r0, [r1, #36]
add.w r0, r0, #1
str r0, [r1, #36]
ldr r1, =0x2000001c
mov.w r0, #-1
str r0, [r1]
bx lr

// SECTION stock3_entry
// Command 3 is an explicit list of LE16 register/value pairs.
push {r0,r1,r2,r3,r4,r5,lr}
mov r3, r1
mov r4, r2
cmp r4, #4
blo stock3_done
tst r4, #3
bne stock3_done
movw r5, #0x2038
stock3_scan:
ldrh r0, [r3]
cmp r0, r5
beq stock3_clear
adds r3, r3, #4
subs r4, r4, #4
bne stock3_scan
b stock3_done
stock3_clear:
mrs r0, primask
cpsid i
ldr r1, =CUSTOM_STATE
movs r2, #0
str r2, [r1, #12]
ldrb r2, [r1, #35]
and.w r2, r2, #1
orr.w r2, r2, #0x30
strb r2, [r1, #35]
dmb sy
msr primask, r0
stock3_done:
pop {r0,r1,r2,r3,r4,r5,lr}
b.w #0x08003b30

// SECTION stock5_entry
// Command 5 is LE16 start/count followed by count LE16 register values.
push {r0,r1,r2,r3,r4,r5,lr}
cmp r2, #6
blo stock5_done
ldrh r3, [r1]
ldrh r4, [r1, #2]
lsls r5, r4, #1
adds r5, r5, #4
cmp r5, r2
bne stock5_done
cmp r4, #0
beq stock5_done
movw r5, #0x2038
cmp r3, r5
bhi stock5_done
adds r3, r3, r4
cmp r3, r5
bls stock5_done
mrs r0, primask
cpsid i
ldr r1, =CUSTOM_STATE
movs r2, #0
str r2, [r1, #12]
ldrb r2, [r1, #35]
and.w r2, r2, #1
orr.w r2, r2, #0x30
strb r2, [r1, #35]
dmb sy
msr primask, r0
stock5_done:
pop {r0,r1,r2,r3,r4,r5,lr}
b.w #0x08003c4c
