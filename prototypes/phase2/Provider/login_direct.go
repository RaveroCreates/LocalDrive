//go:build !v1backend

package main

import "errors"

// The untagged helper remains a protocol probe; the UI uses the pinned-backend build.
func (h *helper) verifyLogin(cookie string) loginResult {
	var login struct {
		Errno *int `json:"errno"`
	}
	if err := h.apiGet("/api/check/login", cookie, nil, &login); err != nil {
		var result loginResult
		if errors.As(err, &result) {
			return result
		}
		return loginProtocol
	}
	return classifyLogin(login.Errno)
}
