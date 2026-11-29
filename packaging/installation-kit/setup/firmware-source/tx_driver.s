// OFFLINE candidate only. Replaces stock TX entry 0x08007064.
// Eight GRB slots / 192 bits are still encoded by unchanged stock 0x080070A4.
// Callee-save r4-r11, SP/LR; never changes PRIMASK or VFP registers.
// No IRQ masking, no NVM, no UART/protocol/audio calls, no new RAM state.
// r0 return: 0 success; 1 DWT stopped; 2 DMA disable; 3 DMA error;
//            4 DMA completion timeout/iteration cap; 5 final latch; 6 config;
//            7 bounded LOW reset delay stopped progressing.
// Caller currently ignores r0. Error always retains forced inactive output.
// This routine now includes the same 200us LOW delay with a finite poll cap.
// Its sole stock caller's obsolete unbounded DWT delay tail must be bypassed.
push.w {r4-r11,lr}
sub sp, sp, #4
ldr r4, =0x40000000
ldr r5, =0x40020030
ldr r6, =0xe0001004
movw r9, #36000
movs r0, #1
mov r10, r0

// Bound the progress check even when CYCCNT is frozen. Do not enable/reset it.
ldr r7, [r6]
movw r8, #256
tx_progress:
ldr r0, [r6]
cmp r0, r7
bne tx_quiesce
subs.w r8, r8, #1
bne tx_progress
b tx_fail

tx_quiesce:
// Stop requests, force LOW, stop counter, disable DMA before reconfiguration.
ldr r0, [r4, #0x0c]
bic r0, r0, #0x400
str r0, [r4, #0x0c]
ldr r0, [r4, #0x18]
bic r0, r0, #0x7000
orr r0, r0, #0x4000
orr r0, r0, #0x800
str r0, [r4, #0x18]
ldr r0, [r4]
bic r0, r0, #1
str r0, [r4]
ldr r0, [r5]
bic r0, r0, #1
str r0, [r5]
movs r0, #2
mov r10, r0
ldr r7, [r6]
movw r8, #0x4000
tx_disable_wait:
ldr r0, [r5]
tst r0, #1
beq tx_disabled
ldr r0, [r6]
subs r0, r0, r7
cmp r0, r9
bhs tx_fail
subs.w r8, r8, #1
bne tx_disable_wait
b tx_fail

tx_disabled:
// Exact known peripheral configuration gate; do not silently repair clocks.
movs r0, #6
mov r10, r0
ldr r0, [r4]
tst r0, #0x7a
bne tx_fail
ldr r0, [r4, #0x18]
tst r0, #0x300
bne tx_fail
ldr r0, [r4, #0x28]
cmp r0, #0
bne tx_fail
ldr r0, [r4, #0x2c]
cmp r0, #89
bne tx_fail
ldr r0, [r4, #0x20]
and r0, r0, #0x30
cmp r0, #0x10
bne tx_fail
ldr r0, [r5, #8]
ldr r1, =0x40000038
cmp r0, r1
bne tx_fail
ldr r0, [r5]
movw r1, #0x7ffe
and r0, r0, r1
movw r1, #0x3290
cmp r0, r1
bne tx_fail
ldr r0, [r4, #4]
tst r0, #8
beq tx_fail

// Prime active zero while LOW. CH1DEN=0 means UPG cannot consume a symbol.
movs r0, #0
str r0, [r4, #0x38]
movs r0, #1
str r0, [r4, #0x14]
// W0C: preserve other status flags, including events racing this write.
movs r0, #1
mvns r0, r0
str r0, [r4, #0x10]
ldr r11, =0x20000300
movs r0, #0
strb r0, [r11, #192]
ldrb r0, [r11]
str r0, [r4, #0x38]
movs r0, #192
str r0, [r5, #4]
add r0, r11, #1
str r0, [r5, #0x0c]
ldr r1, =0x40020004
movw r0, #0x0f00
str r0, [r1]

// active remains zero; first symbol is still shadow. Restore PWM0, then arm
// DMA before CEN. The first LOW period ends by latching P[0].
ldr r0, [r4, #0x18]
bic r0, r0, #0x7000
orr r0, r0, #0x6000
str r0, [r4, #0x18]
ldr r0, [r5]
orr r0, r0, #1
str r0, [r5]
ldr r0, [r4, #0x0c]
orr r0, r0, #0x400
str r0, [r4, #0x0c]
ldr r0, [r4]
orr r0, r0, #1
str r0, [r4]
ldr r7, [r6]
movw r8, #0x4000
ldr r11, =0x40020000
tx_dma_wait:
ldr r0, [r11]
tst r0, #0x800
bne tx_dma_error
tst r0, #0x200
bne tx_dma_done
ldr r0, [r6]
subs r0, r0, r7
cmp r0, r9
bhs tx_dma_timeout
subs.w r8, r8, #1
bne tx_dma_wait
tx_dma_timeout:
// An ISR may have delayed CPU after its earlier status sample. Re-read before
// declaring timeout; hardware may have completed while CPU was elsewhere.
ldr r0, [r11]
tst r0, #0x800
bne tx_dma_error
tst r0, #0x200
bne tx_dma_done
movs r0, #4
mov r10, r0
b tx_fail
tx_dma_error:
movs r0, #3
mov r10, r0
b tx_fail

tx_dma_done:
// TC means P[192]=0 entered shadow; the last data bit is still active.
ldr r0, [r4, #0x0c]
bic r0, r0, #0x400
str r0, [r4, #0x0c]
ldr r0, [r5]
bic r0, r0, #1
str r0, [r5]
movs r0, #2
mov r10, r0
ldr r7, [r6]
movw r8, #0x4000
tx_done_disable_wait:
ldr r0, [r5]
tst r0, #1
beq tx_done_disabled
ldr r0, [r6]
subs r0, r0, r7
cmp r0, r9
bhs tx_fail
subs.w r8, r8, #1
bne tx_done_disable_wait
b tx_fail
tx_done_disabled:
// Do not reset CNT/UPG here: finish the last real data period naturally.
movs r0, #1
mvns r0, r0
str r0, [r4, #0x10]
ldr r7, [r6]
movw r8, #0x4000
tx_latch_wait:
ldr r0, [r4, #0x10]
tst r0, #1
bne tx_latched
ldr r0, [r6]
subs r0, r0, r7
cmp r0, r9
bhs tx_latch_timeout
subs.w r8, r8, #1
bne tx_latch_wait
tx_latch_timeout:
ldr r0, [r4, #0x10]
tst r0, #1
bne tx_latched
movs r0, #5
mov r10, r0
b tx_fail
tx_latched:
ldr r0, [r4]
bic r0, r0, #1
str r0, [r4]
ldr r1, =0x40020004
movw r0, #0x0f00
str r0, [r1]
// Same LOW reset duration, now bounded if DWT stalls after the initial probe.
ldr r7, [r6]
movw r9, #14400
movw r8, #0x4000
tx_reset_low_wait:
ldr r0, [r6]
subs r0, r0, r7
cmp r0, r9
bhs tx_reset_low_done
subs.w r8, r8, #1
bne tx_reset_low_wait
movs r0, #7
mov r10, r0
b tx_fail
tx_reset_low_done:
movs r0, #0
b tx_return

tx_fail:
// No waits in error cleanup. Forced inactive stays set even if DMA is stuck.
// Never depend on writing a shadowed CCR=0 to lower an already HIGH output.
ldr r0, [r4, #0x18]
bic r0, r0, #0x7000
orr r0, r0, #0x4000
str r0, [r4, #0x18]
ldr r0, [r4, #0x0c]
bic r0, r0, #0x400
str r0, [r4, #0x0c]
ldr r0, [r5]
bic r0, r0, #1
str r0, [r5]
ldr r0, [r4]
bic r0, r0, #1
str r0, [r4]
ldr r1, =0x40020004
movw r0, #0x0f00
str r0, [r1]
mov r0, r10
tx_return:
add sp, sp, #4
pop.w {r4-r11,pc}
