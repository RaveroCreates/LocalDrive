//go:build !v1backend

package main

func (h *helper) putVerified(path string, data []byte, verifyOnly bool) byte { return 10 }
func (h *helper) getVerified(path string, size int) ([]byte, byte)           { return nil, 10 }
