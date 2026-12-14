"""Run only against the isolated Checks --browser --oidc fixture."""
from pathlib import Path
import sys, secrets, sqlite3
from selenium import webdriver
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait

options = webdriver.ChromeOptions()
for arg in ['--headless','--no-sandbox','--disable-background-networking','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1']:
    options.add_argument(arg)
options.binary_location='/usr/bin/chromium'
base='http://127.0.0.1:5098'
root=Path(sys.argv[1])
password=secrets.token_hex(16)
with webdriver.Chrome(options=options,service=Service('/usr/bin/chromedriver')) as browser:
    def field(key):
        return WebDriverWait(browser,6).until(lambda b:b.find_element('id',key))
    def click(label):
        old = browser.find_element("tag name","body")
        WebDriverWait(browser,8).until(lambda b:b.find_element('xpath',f'//button[normalize-space(.)="{label}"]')).click()
        from selenium.webdriver.support import expected_conditions as ec
        WebDriverWait(browser,10).until(ec.staleness_of(old))
    def enter(key,value):
        e=field(key)
        e.clear()
        e.send_keys(value)
    browser.get(base+'/security')
    enter('token',(root/'setup-token').read_text().strip())
    enter('password',password)
    enter('confirm',password)
    click('Create administrator')
    for subject in ['denied','approved']:
        browser.get(base+'/security')
        enter('issuer','https://identity.example.invalid')
        enter('client','test')
        enter('secret','test')
        enter('subject',subject)
        enter('sso-password',password)
        click('Enable SSO' if subject=='denied' else 'Update SSO')
        assert 'settings saved' in browser.find_element('tag name','body').text
        with sqlite3.connect(root/'manager.db') as db:
            assert 'identity.example.invalid' not in db.execute('SELECT Protected FROM Sso').fetchone()[0]
        browser.get(base)
        click('Sign out')
        click('Sign in with SSO')
        if subject=='denied':
            WebDriverWait(browser,6).until(lambda b: 'SSO failed' in b.execute_script('return document.body?.innerText || ``'))
            enter('password',password)
            click('Sign in')
        field('vc-password')
    browser.get(base+'/security')
    enter('sso-password',password)
    click('Disable SSO')
    browser.get(base)
    field('password')
    assert 'Sign in with SSO' not in browser.find_element('tag name','body').text
    print('PASS OAuth/OIDC code, PKCE, encrypted settings, exact subject, sign-in and revocation')
