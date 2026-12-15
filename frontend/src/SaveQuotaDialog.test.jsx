// The save-backup quota dialog in User Management (ROADMAP AG-6).
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { useState } from 'react'
import SaveQuotaDialog from './SaveQuotaDialog'
import { api } from './api'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

const GB = 1000 ** 3
const VIEW = { storedBytes: 2 * GB, reservedBytes: 0, quotaBytes: 5 * GB, defaultQuotaBytes: 5 * GB, custom: false }

function Harness({ onSaved = () => {} }) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <button type="button" onClick={() => setOpen(true)}>Backup storage for ann</button>
      {open && <SaveQuotaDialog target={{ id: 4, username: 'ann' }} onClose={() => setOpen(false)}
                                onSaved={(u, q) => { setOpen(false); onSaved(u, q) }} />}
    </>
  )
}

const openDialog = async () => {
  const opener = screen.getByRole('button', { name: 'Backup storage for ann' })
  opener.focus()
  fireEvent.click(opener)
  return opener
}

describe('SaveQuotaDialog (AG-6)', () => {
  it('shows the usage, focuses the field, and saves the quota in bytes', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: VIEW })
    const put = vi.spyOn(api, 'put').mockResolvedValue({ data: { ...VIEW, quotaBytes: 10 * GB, custom: true } })
    const onSaved = vi.fn()
    render(<Harness onSaved={onSaved} />)
    const opener = await openDialog()
    const input = await screen.findByLabelText('Quota in GB')
    expect(document.activeElement).toBe(input)
    expect(input.value).toBe('5')
    expect(document.querySelector(".quota-note").textContent).toMatch(/^Uses 2\.0 GB of 5\.0 GB \(the default\)\.$/)
    fireEvent.change(input, { target: { value: '10' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(onSaved).toHaveBeenCalled())
    expect(put).toHaveBeenCalledWith(expect.stringMatching(/\/users\/4\/save-quota$/), { quotaBytes: 10 * GB })
    await waitFor(() => expect(document.activeElement).toBe(opener))
  })

  it('refuses a value that is not 0-1024 GB with one decimal, says why, and keeps focus in the field', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: VIEW })
    const put = vi.spyOn(api, 'put')
    render(<Harness />)
    await openDialog()
    const input = await screen.findByLabelText('Quota in GB')
    for (const bad of ['-1', '1.25', 'lots', '1000.5', '']) {
      fireEvent.change(input, { target: { value: bad } })
      fireEvent.submit(input.closest('form'))
      expect(screen.getByRole('alert').textContent).toMatch(/from 0 to 1000/)
      expect(input.getAttribute('aria-invalid')).toBe('true')
      expect(document.activeElement).toBe(input)
    }
    expect(put).not.toHaveBeenCalled()
  })

  it('a custom quota can go back to the default (null)', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: { ...VIEW, quotaBytes: GB / 2, custom: true } })
    const put = vi.spyOn(api, 'put').mockResolvedValue({ data: VIEW })
    render(<Harness />)
    await openDialog()
    expect((await screen.findByLabelText('Quota in GB')).value).toBe('0.5')
    fireEvent.click(screen.getByRole('button', { name: /Use the default/ }))
    await waitFor(() => expect(put).toHaveBeenCalledWith(expect.any(String), { quotaBytes: null }))
  })

  it('a refused save shows the server\'s message and stays open', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: VIEW })
    vi.spyOn(api, 'put').mockRejectedValue({ response: { status: 404, data: { error: 'User not found' } } })
    render(<Harness />)
    await openDialog()
    fireEvent.click(await screen.findByRole('button', { name: 'Save' }))
    expect(await screen.findByText('User not found')).toBeTruthy()
    expect(document.activeElement).toBe(screen.getByLabelText('Quota in GB'))
  })

  it('a 5xx never shows the server\'s text; an account over its quota says so', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: { ...VIEW, storedBytes: 6 * GB } })
    vi.spyOn(api, 'put').mockRejectedValue({ response: { status: 500, data: { error: 'Internal server error' } } })
    render(<Harness />)
    await openDialog()
    expect(await screen.findByText(/Over the quota: new backups and restores are refused/)).toBeTruthy()
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText(/Couldn.t save the quota/)).toBeTruthy()
    expect(screen.queryByText('Internal server error')).toBeNull()
  })

  it('the account name is in the dialog\'s name', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: VIEW })
    render(<Harness />)
    await openDialog()
    expect(screen.getByRole('dialog', { name: 'Backup storage ann' })).toBeTruthy()
  })

  it('a failed load says so, and Try again asks again without dropping focus to <body>', async () => {
    const get = vi.spyOn(api, 'get').mockRejectedValueOnce(new Error('down')).mockResolvedValue({ data: VIEW })
    render(<Harness />)
    await openDialog()
    fireEvent.click(await screen.findByRole('button', { name: 'Try again' }))
    expect(document.activeElement).not.toBe(document.body)
    await screen.findByLabelText('Quota in GB')
    expect(get).toHaveBeenCalledTimes(2)
  })

  it('Escape closes it and focus returns to the opener', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: VIEW })
    render(<Harness />)
    const opener = await openDialog()
    const input = await screen.findByLabelText('Quota in GB')
    fireEvent.keyDown(input, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).toBeNull()
    expect(document.activeElement).toBe(opener)
  })
})
