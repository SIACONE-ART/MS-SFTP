// SPDX-License-Identifier: AGPL-3.0-only
package main

import (
    "context"
    "errors"
    "fmt"
    "net"
    "syscall"
    "testing"
)

func TestV2Route(t *testing.T) {
 id:="0123456789abcdef0123456789abcdef"
 base:="/v2/uploads/"+id
 for _,tc:=range []struct{method,path string; ok,part bool}{
  {"GET","/v2/capabilities",true,false},
  {"POST","/v2/downloads",true,false},
  {"GET","/v2/downloads/"+id,true,false},
  {"DELETE","/v2/downloads/"+id,true,false},
  {"GET","/v2/downloads/"+id+"/parts/32767",true,false},
  {"GET","/v2/downloads/"+id+"/parts/32768",false,false},
  {"PUT","/v2/downloads/"+id+"/parts/0",false,false},
  {"POST","/v2/downloads/"+id+"/commit",false,false},
  {"POST","/v2/uploads",true,false},
  {"GET",base,true,false},
  {"DELETE",base,true,false},
  {"POST",base+"/commit",true,false},
  {"PUT",base+"/parts/0",true,true},
  {"PUT",base+"/parts/32767",true,true},
  {"PUT",base+"/parts/-1",false,false},
  {"PUT",base+"/parts/32768",false,false},
  {"PUT",base+"/parts/01",false,false},
  {"PUT",base+"/parts/0/evil",false,false},
  {"POST",base+"/parts/0",false,false},
  {"GET","/v2/uploads/../admin",false,false},
  {"POST","/v1/admin/settings",false,false},
  {"PUT","/v2/uploads/ABC/parts/0",false,false},
 }{
  ok,part:=v2Route(tc.method,tc.path)
  if ok!=tc.ok||part!=tc.part{t.Errorf("%s %s: got (%v,%v)",tc.method,tc.path,ok,part)}
 }
}

// The supplied local helper already supports bounded v1 file intervals.
// The v2 upload route changes must not broaden those ranges.
func TestExistingByteRanges(t *testing.T) {
 for _,tc:=range []struct{value string;first,last int64;ok bool}{
  {"bytes=0-2",0,2,true},
  {"bytes=3-5",3,5,true},
  {"bytes=1073741823-1073741823",1073741823,1073741823,true},
  {"bytes=0-1073741824",0,0,false},
  {"bytes=-5",0,0,false},
  {"bytes=0-",0,0,false},
  {"bytes=0-1,3-4",0,0,false},
  {"bytes=01-2",0,0,false},
  {"bytes=2-1",0,0,false},
 }{
  first,last,ok:=byteRange(tc.value)
  if ok!=tc.ok||ok&&(first!=tc.first||last!=tc.last){t.Errorf("%s: got (%d,%d,%v)",tc.value,first,last,ok)}
 }
}

func TestDiagnosticContract(t *testing.T) {
    for _, tc := range []struct{err error; pair bool; want diagnostic}{
        {fmt.Errorf("wrapped: %w", certificatePin), false, certificatePin},
        {fmt.Errorf("wrapped: %w", &net.DNSError{Err:"fixture", Name:"private.example"}), false, "DNS_FAILED"},
        {context.DeadlineExceeded, false, "QUIC_TIMEOUT"},
        {context.DeadlineExceeded, true, "TCP_TIMEOUT"},
        {syscall.ECONNREFUSED, false, "UDP_REFUSED"},
        {syscall.ECONNREFUSED, true, "TCP_REFUSED"},
        {errors.New("private transport details"), false, "QUIC_TRANSPORT"},
        {errors.New("private transport details"), true, "TCP_TRANSPORT"},
    } {
        got := transportDiagnostic(tc.err,tc.pair)
        if got != tc.want || descriptions[got] == "" { t.Fatalf("classification %s, want %s",got,tc.want) }
    }
}
