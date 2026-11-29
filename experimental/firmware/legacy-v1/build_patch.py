"""Reproducible offline-only DM30 1.2.9 patch builder; no transport imports.

Reads a hash-locked original and assembly sources. Writes candidate evidence.
Never loads vendor code, opens a device, resets, unlocks, or flashes anything.
"""
from pathlib import Path
import argparse, hashlib, json, re, struct, sys

HERE=Path(__file__).resolve().parent
from keystone import Ks,KS_ARCH_ARM,KS_MODE_THUMB,KS_MODE_LITTLE_ENDIAN
from capstone import Cs,CS_ARCH_ARM,CS_MODE_THUMB,CS_MODE_MCLASS

BASE=0x08003400
EXPECTED_SHA='328c729835289dad5ecbeb5e2726083d72f8629747599acfae57fabcc06b83fd'
STATE=0x20001BA8
SYMBOLS={'CUSTOM_STATE':STATE,'CUSTOM_MAGIC':0x31524344,
         'CUSTOM_TIMEOUT_TICKS':1000,'RING_RGB_START':0x200009B4}

def sha(b):return hashlib.sha256(b).hexdigest()
def clean_assembly(text):
    text='\n'.join(x.split('//',1)[0] for x in text.splitlines())
    for key,value in SYMBOLS.items():text=re.sub(r'\b'+key+r'\b',hex(value),text)
    # Keystone 0.9.2 does not recognize the PRIMASK register spelling.
    # Emit the architectural MRS/MSR encodings, independently disassembled below.
    text=re.sub(r'\bmrs\s+r(\d+),\s*primask',lambda m:'.byte 0xef,0xf3,0x10,'+hex(0x80+int(m[1])),text,flags=re.I)
    text=re.sub(r'\bmsr\s+primask,\s*r(\d+)',lambda m:'.byte '+hex(0x80+int(m[1]))+',0xf3,0x10,0x88',text,flags=re.I)
    text=re.sub(r'\budiv\s+r0,\s*r0,\s*r7', '.byte 0xb0,0xfb,0xf7,0xf0',text,flags=re.I)
    return text

def crc32_mcu(data):
    assert len(data)%4==0
    state=0xffffffff
    for pos in range(0,len(data),4):
        for byte in data[pos:pos+4][::-1]:
            state^=byte<<24
            for _ in range(8):state=((state<<1)^0x04c11db7 if state&0x80000000 else state<<1)&0xffffffff
    return state

def build(original_path,output_dir=None):
    original_path=Path(original_path)
    out=Path(output_dir) if output_dir else HERE/'build'
    original=original_path.read_bytes()
    if sha(original)!=EXPECTED_SHA or len(original)!=22972:raise ValueError('Original image hash/length gate failed; no other model/version is accepted')
    # Audit the owning scatter descriptor and exact ARM runtime stack/heap ABI.
    assert struct.unpack_from('<I',original,0)[0]==0x20001BA8
    assert struct.unpack_from('<4I',original,0x08003660-BASE)==(0x20001368,0x20001BA8,0x200013A8,0x200013A8)
    assert struct.unpack_from('<4I',original,0x08008C08-BASE)==(0x08008DBC,0x200002F0,6328,0x080035E8)
    assert STATE==0x200002F0+6328
    assert STATE+64<=0x20002000
    # Existing heap/stack storage is not borrowed or moved.
    ks=Ks(KS_ARCH_ARM,KS_MODE_THUMB|KS_MODE_LITTLE_ENDIAN)
    cs=Cs(CS_ARCH_ARM,CS_MODE_THUMB|CS_MODE_MCLASS)
    candidate=bytearray(original);components={};disassembly=[]
    def append_component(name,source):
        while len(candidate)%4:candidate.append(0)
        addr=BASE+len(candidate)
        cleaned=clean_assembly(source)
        blob=bytearray(ks.asm(cleaned,addr=addr)[0])
        if not blob:raise ValueError('Empty assembly component '+name)
        # Keystone 0.9.2 omits .byte sizes from absolute branch PC calculation
        # inside a mixed source unit. Local-label branches account for them.
        # Re-encode each explicit absolute tail branch separately at its actual
        # decoded address, then independently assert the destination.
        tails=[int(m[1],16) for m in re.finditer(r'^\s*b\.w\s+#(0x[0-9a-fA-F]+)\s*$',cleaned,re.M)]
        ext=[i for i in cs.disasm(bytes(blob),addr) if i.mnemonic=='b.w' and not addr<=int(i.op_str.lstrip('#'),16)<addr+len(blob)]
        assert len(tails)==len(ext),(name,tails,[(hex(i.address),i.op_str) for i in ext])
        fixups=[]
        for target,ins in zip(tails,ext):
            new=bytes(ks.asm('b.w #'+hex(target),addr=ins.address)[0]);assert len(new)==ins.size==4
            checked=list(cs.disasm(new,ins.address));assert len(checked)==1 and int(checked[0].op_str.lstrip('#'),16)==target
            fixups.append({'address':hex(ins.address),'target':hex(target),'before':ins.bytes.hex(),'after':new.hex()})
            blob[ins.address-addr:ins.address-addr+4]=new
        blob=bytes(blob)
        candidate.extend(blob)
        components[name]={'address':hex(addr),'thumb_entry':hex(addr|1),'length':len(blob),'sha256':sha(blob),'absolute_branch_fixups':fixups}
        disassembly.append('\n'+name+'\n'+'\n'.join(f'{i.address:08X} {i.bytes.hex():10s} {i.mnemonic} {i.op_str}' for i in cs.disasm(blob,addr)))
        return addr
    protocol_source=(HERE/'protocol_patch.s').read_text(encoding='utf-8')
    protocol_addr=append_component('protocol_handler',protocol_source)
    chunks=re.split(r'^// SECTION ([a-z0-9_]+)\s*$',(HERE/'led_patch.s').read_text(encoding='utf-8'),flags=re.M)
    assert not chunks[0].strip()
    addresses={}
    for i in range(1,len(chunks),2):addresses[chunks[i]]=append_component(chunks[i],chunks[i+1])
    while len(candidate)%4:candidate.append(0)
    patches=[]
    def replace(va,expected,new,reason):
        off=va-BASE
        assert original[off:off+len(expected)]==expected,(hex(va),original[off:off+len(expected)].hex(),expected.hex())
        assert len(expected)==len(new)
        candidate[off:off+len(new)]=new
        patches.append({'address':hex(va),'offset':hex(off),'before':expected.hex(),'after':new.hex(),'reason':reason})
    def branch(addr,dest):return bytes(ks.asm('b.w #'+hex(dest),addr=addr)[0])
    replace(0x08008BC4,struct.pack('<I',0x08003A39),struct.pack('<I',protocol_addr|1),'Private opcode 0; table entries 1/2 remain stock no-ops')
    replace(0x08006EC4,bytes.fromhex('2de9f043'),branch(0x08006EC4,addresses['led_entry']),'LED-only wrapper; stock prologue replayed on inactive/fallback path')
    replace(0x080048D8,bytes.fromhex('02494ff0ff30'),branch(0x080048D8,addresses['tick_entry'])+bytes.fromhex('00bf'),'Existing timer callback adds bounded custom uptime then retains stock flag store')
    replace(0x08008BD0,struct.pack('<I',0x08003B31),struct.pack('<I',addresses['stock3_entry']|1),'Explicit stock preset register write clears volatile custom mode before stock handler')
    replace(0x08008BD8,struct.pack('<I',0x08003C4D),struct.pack('<I',addresses['stock5_entry']|1),'Consecutive stock writes spanning preset register clear volatile custom mode')
    replace(0x08008C10,struct.pack('<I',6328),struct.pack('<I',6392),'Zero exactly the 64-byte reserved custom state above unchanged stock SP')
    assert BASE+len(candidate)<0x0800DC00,'Appended code would collide with first observed persistence region'
    allowed={i for p in patches for i in range(int(p['offset'],16),int(p['offset'],16)+len(bytes.fromhex(p['before'])))}
    actual={i for i,(a,b) in enumerate(zip(original,candidate)) if a!=b}
    assert actual<=allowed
    # Explicit invariants: vector, stack/heap descriptor, option/clock code,
    # full old LED body/hues, audio and persistence helpers remain stock.
    protected=[(BASE,BASE+0x130),(0x0800364C,0x08003670),(0x08005FA8,0x080060E6),
               (0x08006EC8,0x08007064),(0x08007388,0x0800783C),(0x08008A8C,0x08008AA4)]
    for lo,hi in protected:assert candidate[lo-BASE:hi-BASE]==original[lo-BASE:hi-BASE]
    memory=json.loads((HERE/'memory-map.json').read_text(encoding='utf-8'))
    manifest={'format_version':1,'status':'OFFLINE CANDIDATE; NO DEVICE I/O; NOT INSTALLED OR HARDWARE-VALIDATED',
      'model':'DM30 PID 0x0101 only','base_server_version':'1.2.9','installed_version_scope':'Original installed 1.0.6 image and its ARM bootloader unavailable; not a patch of 1.0.6',
      'stock_path':str(original_path.resolve()),'stock_sha256':sha(original),'stock_length':len(original),
      'candidate_path':str((out/'candidate.raw.bin').resolve()),'candidate_sha256':sha(candidate),'candidate_length':len(candidate),
      'load_base':hex(BASE),'candidate_crc32_mcu':hex(crc32_mcu(candidate)),
      'components':components,'patches':patches,'unchanged_original_bytes':len(original)-len(actual),
      'changed_original_bytes':len(actual),'appended_bytes':len(candidate)-len(original),
      'protected_ranges':[[hex(lo),hex(hi)] for lo,hi in protected],'memory':memory,
      'assembly_sources':{p.name:sha(p.read_bytes()) for p in (HERE/'led_patch.s',HERE/'protocol_patch.s')},
      'safety':{'actual_ram_density_known':False,'minimum_8KiB_ram_inferred':True,'initial_sp_and_heap_stack_limits_unchanged':True,
        'new_ram_storage_initialized_by_scatter':True,'private_mode_persisted':False,'factory_or_settings_backup_obtained':False,
        'lossless_rollback_proven':False,'cold_boot_proven':False,'device_io':False,'flash_performed':False}}
    out.mkdir(parents=True,exist_ok=True)
    (out/'candidate.raw.bin').write_bytes(candidate)
    (out/'manifest.json').write_text(json.dumps(manifest,indent=2)+'\n',encoding='utf-8')
    (out/'disassembly.txt').write_text('\n'.join(disassembly)+'\n',encoding='utf-8')
    (out/'diff.json').write_text(json.dumps(patches,indent=2)+'\n',encoding='utf-8')
    return manifest

def main():
    p=argparse.ArgumentParser(description=__doc__);p.add_argument('--original',type=Path,required=True,help='User-supplied exact stock MCU1.2.9 raw image; never bundled or downloaded');p.add_argument('--output',type=Path)
    a=p.parse_args();m=build(a.original,a.output)
    print(json.dumps({k:m[k] for k in ('candidate_path','candidate_sha256','candidate_length','changed_original_bytes','appended_bytes','components')},indent=2))
if __name__=='__main__':main()
