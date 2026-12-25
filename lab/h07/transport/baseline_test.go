//go:build !h07

package main

import "testing"

func monitor(*singleBind)                                    {}
func finishMonitor(*testing.T, *singleBind, *result, string) {}
