"""Run against Checks --browser only. Pass its temporary directory as argv[1]."""
from pathlib import Path
import sys, secrets
from selenium import webdriver
from selenium.webdriver.common.action_chains import ActionChains
from selenium.webdriver.chrome.service import Service
from selenium.webdriver.support.ui import WebDriverWait, Select
from selenium.webdriver.common.keys import Keys

options = webdriver.ChromeOptions()
for arg in ['--headless', '--no-sandbox','--disable-dev-shm-usage','--disable-background-networking','--disable-component-update','--disable-sync','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE localhost, EXCLUDE 127.0.0.1','--window-size=1360,940']:
    options.add_argument(arg)
options.binary_location='/usr/bin/chromium'
base='http://127.0.0.1:5086' if '--screens' in sys.argv else 'http://127.0.0.1:5099'
root=Path(sys.argv[1])
password=secrets.token_hex(16)
with webdriver.Chrome(options=options,service=Service('/usr/bin/chromedriver')) as driver:
    def field(name):
        return WebDriverWait(driver, 5).until(lambda d: d.find_element("id",name))
    def text():
        return driver.execute_script("return document.body?.innerText") or ""
    def wait(label):
        WebDriverWait(driver,18).until(lambda d: label in text())
        print('PASS',label,flush=True)
    def click(label):
        button = driver.find_element('xpath',f'//button[normalize-space(.)="{label}"]')
        driver.execute_script("arguments[0].scrollIntoView({block:'center'})",button)
        button.click()
    def snapshot(name):
        for theme in ['light','dark']:
            Select(field('appearance')).select_by_value(theme)
            assert driver.execute_script('return getComputedStyle(document.documentElement).colorScheme') == theme
            driver.save_screenshot(str(root/(name+'-'+theme+'.png')))
            assert driver.execute_script('return document.documentElement.scrollWidth<=window.innerWidth')
    def pick(element, instant=True):
        click("Explain item" if instant else "Select & ask")
        WebDriverWait(driver,5).until(lambda d: d.find_elements('css selector','.ask-shield'))
        driver.execute_script("arguments[0].scrollIntoView({block:'center',behavior:'instant'})", element)
        ActionChains(driver).move_to_element(element).click().perform()
        WebDriverWait(driver,5).until(lambda d: not d.find_elements('css selector','.ask-shield'))
        wait("Asking about")
    def emulate(theme):
        driver.execute_cdp_cmd('Emulation.setEmulatedMedia',{'features':[{'name':'prefers-color-scheme','value':theme}]})
        return driver.execute_script('return getComputedStyle(document.body).backgroundColor')
    try:
        driver.get(base+'/download/1/kubeconfig')
        wait('Set up administrator')
        if '--ova' in sys.argv:
            assert driver.execute_async_script("""
                const done = arguments[0];
                fetch('/images/1/ova', {method:'POST', redirect:'manual'})
                    .then(r=>done(r.type === 'opaqueredirect' || [401,403].includes(r.status)));
            """)
        assert field('appearance').get_attribute('value')=='system'
        assert emulate('light') != emulate('dark')
        field('token').send_keys(Keys.TAB)
        assert driver.execute_script("return document.activeElement.id==='password' && getComputedStyle(document.activeElement).outlineStyle==='solid'")
        snapshot('setup')
        driver.refresh()
        assert field('appearance').get_attribute('value')=='dark'
        assert emulate('light') == emulate('dark')
        driver.set_window_size(390,844)
        snapshot('mobile')
        if '--setup-guide' in sys.argv:
            driver.execute_cdp_cmd('Browser.grantPermissions', {'origin': base, 'permissions': ['clipboardReadWrite', 'clipboardSanitizedWrite']})
            summary = driver.find_element('css selector','.token-guide summary')
            summary.send_keys(Keys.ENTER)
            blocks = driver.find_elements('css selector','.token-guide details .command-block')
            assert len(blocks) == 2
            for block, expected in zip(blocks, ['docker ps --format "{{.ID}}  {{.Names}}  {{.Image}}"', 'docker exec CONTAINER cat /state/data/setup-token']):
                block.find_element('tag name','button').click()
                WebDriverWait(driver,5).until(lambda d: 'copied' in block.text)
                assert driver.execute_async_script('let done=arguments[0];navigator.clipboard.readText().then(done)') == expected
            for width in (390,1360):
                driver.set_window_size(width,940)
                driver.execute_script("arguments[0].scrollIntoView({block:'start',behavior:'instant'})", summary)
                snapshot('setup-guide-'+str(width))
            summary.click()
        driver.set_window_size(1360,940)
        for token in ['invalid',(root/'setup-token').read_text().strip()]:
            field('token').send_keys(token)
            field('password').send_keys(password)
            field('confirm').send_keys(password)
            click('Create administrator')
            if token=='invalid': wait('Setup failed')
        wait('Connect to vCenter')
        def check_recall(mode):
            for question in ('Do you know Python code?', 'I mean how to print number 1 to 10 to the console using Python.'):
                field('ask-input').send_keys(question, Keys.ENTER)
                wait(question)
                turn = driver.find_elements('css selector','.ask-turn')[-1]
                assert 'couldn’t connect that to the TCM guide' in turn.text and 'Granite' not in turn.text
                assert not driver.find_elements('css selector','.ask-feed .ask-choices,.ask-here')
            field('ask-input').send_keys('What questions have I asked so far?', Keys.ENTER)
            wait('From the recent history')
            items = [item.text for item in driver.find_elements('css selector','.ask-recap li')]
            assert items[-2] == 'Do you know Python code?' and items[-1] == question
            assert 'what model are you?' in items
            snapshot('recall-' + mode)
            turns = driver.find_elements('css selector','.ask-turn')
            field('ask-input').send_keys('unfinished draft')
            for width in (1360, 390):
                driver.set_window_size(width,844)
                jump = driver.find_element('css selector','.ask-recap .ask-jump')
                if width == 390:
                    jump.send_keys(Keys.ENTER)
                else:
                    jump.click()
                target = field(jump.get_attribute('aria-controls'))
                assert target == turns[0] and driver.switch_to.active_element == target
                assert driver.execute_script('''
                    const top = document.querySelector('.ask-feed').getBoundingClientRect().top;
                    return Math.abs(arguments[0].getBoundingClientRect().top - top) < 20;
                ''',target)
                back = target.find_element('css selector','.ask-return')
                assert back.is_displayed()
                back.click()
                assert driver.switch_to.active_element == jump and not back.is_displayed()
                assert field('ask-input').get_attribute('value') == 'unfinished draft'
                assert driver.find_elements('css selector','.ask-turn') == turns
            driver.set_window_size(1360,940)
            field('ask-input').send_keys(Keys.CONTROL,'a',Keys.NULL,Keys.BACKSPACE)
            print('PASS recap navigation and draft preservation',flush=True)
        if '--setup-guide' in sys.argv:
            assert not (root/'setup-token').exists()
            print('PASS direct container setup guide, clipboard and first run')
            sys.exit(0)
        if '--granite' in sys.argv:
            def control(selector):
                return WebDriverWait(driver, 10).until(lambda d: d.find_element('css selector', selector))
            control('.ask-toggle').click()
            control('.ask-model summary').click()
            click('Enable Granite')
            WebDriverWait(driver, 300).until(lambda d: 'Disable Granite' in text() or d.find_elements('css selector', '.ask-model [role="alert"]'))
            assert 'Disable Granite' in text(), control('.ask-model').text
            control('.ask-model summary').click()
            for question, answer in [('how goes it?', 'All good here.'), ('who are you?', 'I’m Ask TCM'),
                                     ("what is this app's name?", 'This is Talos Cluster Manager'),
                                     ('what model are you?', 'I use IBM Granite 4.0 Nano 350M')]:
                field('ask-input').send_keys(question, Keys.ENTER)
                wait(answer)
            assert not driver.find_elements('css selector', '.ask-turn h3')
            check_recall('granite')
            for question in ['How do I add more workers?', 'Can my Gateway share the Kubernetes VIP?', 'Why is DRS unavailable?', 'What happens if I cordon a node?']:
                field('ask-input').send_keys(question, Keys.ENTER)
                wait(question)
                WebDriverWait(driver, 20).until(lambda d: 'Granite is checking' not in text())
                turn = driver.find_elements('css selector', '.ask-turn')[-1].text
                assert 'unavailable · Showing' not in turn, turn
                print(turn, flush=True)
            assert 'Cordon blocks normal scheduling' in turn and 'Existing pods keep running' in turn
            assert any('Granite ·' in t.text for t in driver.find_elements('css selector', '.ask-turn'))
            snapshot('granite')
            field('ask-input').send_keys('Could I handle that differently?', Keys.ENTER)
            wait('Could I handle that differently?')
            WebDriverWait(driver, 20).until(lambda d: 'Granite is checking' not in text())
            driver.set_window_size(390,844)
            snapshot('granite-phone')
            driver.set_window_size(1360,940)
            driver.refresh()
            wait('Granite 350M enabled')
            wait('How do I add more workers?')
            click('Clear chat')
            field('ask-input').send_keys('How can I add more workers?', Keys.ENTER)
            wait('How can I add more workers?')
            click('Clear chat')
            wait('What would you like to do?')
            control('.ask-model summary').click()
            click('Disable Granite')
            wait('Enable Granite')
            assert not driver.find_elements('css selector', '.ask-turn')
            click('Enable Granite')
            wait('Disable Granite')
            control('.ask-model summary').click()
            next((root / 'assistant').glob('*.gguf')).unlink()
            field('ask-input').send_keys('What does cordon mean?', Keys.ENTER)
            wait('Local AI unavailable')
            wait('Existing pods keep running')
            print('PASS Granite setup, questions, reload, clear, disable, cached setup and missing model fallback', flush=True)
            sys.exit(0)
        if '--assistant' in sys.argv:
            def button(selector):
                return WebDriverWait(driver, 8).until(lambda d: d.find_element('css selector', selector))
            def ask(question):
                field('ask-input').send_keys(question, Keys.ENTER)
            button('.ask-toggle').click()
            wait('What would you like to do?')
            snapshot('assistant-start')
            click('Explain item')
            button('.ask-shield')
            ActionChains(driver).send_keys(Keys.ESCAPE).perform()
            WebDriverWait(driver,5).until(lambda d: not d.find_elements('css selector','.ask-shield'))
            assert not driver.find_elements('css selector','.ask-turn')
            click('Explain item')
            button('.ask-shield')
            ActionChains(driver).send_keys(Keys.TAB).perform()
            WebDriverWait(driver,5).until(lambda d: button('.ask-outline').rect['width'] > 2)
            driver.save_screenshot(str(root/'picker-keyboard.png'))
            ActionChains(driver).send_keys(Keys.ENTER).perform()
            wait('Asking about')
            button('.ask-selection button').click()
            WebDriverWait(driver,5).until(lambda d: not d.find_elements('css selector','.ask-selection'))
            pick(button('.connection-form button[type=submit]'))
            wait('First test TLS')
            assert not driver.execute_script('return document.querySelector(".connection-form").matches(":user-invalid")')
            field('vc-password').send_keys('private-canary')
            driver.execute_script('''
                const field = document.querySelector("#vc-password");
                Object.defineProperty(field, "value", { configurable: true, get() {
                    window.readPrivate = true;
                    return "private-canary";
                }});
            ''')
            pick(field('vc-password'))
            wait('The field value is excluded')
            wait('Rotating this password')
            assert 'private-canary' not in field('ask-panel').text
            assert not driver.execute_script('delete document.querySelector("#vc-password").value; return window.readPrivate')
            pick(button('#navigation button:disabled'))
            wait('Connect to vCenter to enable')
            pick(button('[aria-label="Sign out"] svg'))
            wait('Background deployments keep running')
            assert field('vc-password').get_attribute('value') == 'private-canary'
            snapshot('assistant-picker')
            driver.set_window_size(390,844)
            pick(field('appearance'))
            wait('Current setting is Dark.')
            driver.save_screenshot(str(root/'picker-phone.png'))
            driver.set_window_size(1360,940)
            click('Clear chat')
            wait('What would you like to do?')
            ask('how goes it?')
            wait('All good here.')
            ask('who are you?')
            wait('I’m Ask TCM, your local guide')
            ask("what is this app's name?")
            wait('This is Talos Cluster Manager')
            ask('what model are you?')
            wait('Granite is off')
            check_recall('guide')
            ask('how do I create my first cluster?')
            wait('Open vCenter settings first')
            assert len(driver.find_elements('css selector', '.ask-turn h3')) == 1
            ask('what model are you?')
            WebDriverWait(driver,5).until(lambda d: len(d.find_elements('css selector','.ask-turn')) == 9)
            ask('show my questions')
            WebDriverWait(driver,5).until(lambda d: len(d.find_elements('css selector','.ask-recap')) == 2)
            repeated = [b for b in driver.find_elements('css selector','.ask-recap')[-1].find_elements('tag name','button')
                        if b.text == 'what model are you?']
            assert len(repeated) == 2 and len({b.get_attribute('aria-controls') for b in repeated}) == 2
            for phrase in ('hi there', 'hello there', 'thanks'):
                ask(phrase)
                WebDriverWait(driver,5).until(lambda d: phrase in d.find_elements('css selector','.ask-question')[-1].text)
            wait('Older answers have left')
            assert all(driver.find_elements('id',b.get_attribute('aria-controls')) for b in driver.find_elements('css selector','.ask-jump'))
            click('Clear chat')
            click('Topics')
            wait('Browse the TCM guide')
            assert len(driver.find_elements('css selector', '.ask-choices button')) >= 63
            button('.ask-choices button').click()
            button('.ask-turn')
            click('Clear chat')
            wait('What would you like to do?')
            ask('cool, thanks!')
            wait('You’re welcome!')
            ask("what's the f5 stuff I see in this app?")
            wait('external load balancer')
            ask('Do I need it?')
            wait('leave the F5 VIP blank')
            ask('What is Kyverno?')
            wait('No policies are added')
            snapshot('assistant-references')
            click('Clear chat')
            wait('What would you like to do?')
            ask('Can I expand my cluster?')
            wait('How do I add or remove workers?')
            ask('can it happen automatically?')
            wait('How does automatic scale-out work?')
            field('ask-input').send_keys('How do I register another passkey?')
            driver.find_element('css selector', '#navigation a[href="/users"]').click()
            wait('How does automatic scale-out work?')
            assert field('ask-input').get_attribute('value').endswith('passkey?')
            field('ask-input').send_keys(Keys.ENTER)
            wait('How do I register a passkey?')
            driver.set_window_size(1540,940)
            snapshot('assistant-users')
            original = driver.current_window_handle
            field('ask-input').send_keys('my draft')
            button('.ask-turn a[href="/my-security"]').click()
            WebDriverWait(driver, 8).until(lambda d: d.current_url.endswith('/my-security'))
            wait('How do I register a passkey?')
            assert driver.current_window_handle == original and len(driver.window_handles) == 1
            assert field('ask-input').get_attribute('value') == 'my draft'
            field('ask-input').send_keys(Keys.CONTROL, 'a', Keys.BACKSPACE)
            driver.switch_to.new_window('tab')
            driver.get(base+'/audit')
            wait('How do I register a passkey?')
            ask('what can i do here?')
            wait('How can I find who changed something?')
            driver.close()
            driver.switch_to.window(original)
            wait('How can I find who changed something?')
            field('ask-input').send_keys(Keys.ESCAPE)
            WebDriverWait(driver, 5).until(lambda d: not d.find_elements('id', 'ask-panel'))
            assert driver.execute_script("return document.activeElement.matches('.ask-toggle')")
            button('.ask-toggle').click()
            wait('How do I register a passkey?')
            driver.set_window_size(390,844)
            snapshot('assistant-phone')
            driver.set_window_size(1540,940)
            ask('token: synthetic')
            wait('Remove any credentials')
            click('Clear chat')
            wait('What would you like to do?')
            ask('How does DRS work?')
            wait('Why is host separation unavailable?')
            driver.refresh()
            wait('Why is host separation unavailable?')
            driver.switch_to.new_window('tab')
            driver.get(base+'/logs')
            wait('Why is host separation unavailable?')
            button('button[aria-label="Sign out"]').click()
            field('login-user')
            driver.close()
            driver.switch_to.window(original)
            WebDriverWait(driver, 8).until(lambda d: not d.find_elements('id', 'ask-panel'))
            driver.get(base+'/login')
            field('login-user')
            assert not driver.find_elements('id', 'ask-panel')
            field('password').send_keys(password, Keys.ENTER)
            wait('Connect to vCenter')
            button('.ask-toggle').click()
            wait('What would you like to do?')
            assert not driver.find_elements('css selector', '.ask-turn')
            print('PASS assistant tabs, draft, history, refresh, follow-up, keyboard, session isolation', flush=True)
            sys.exit(0)
        inventory = '#navigation section[aria-labelledby="inventory-title"]'
        for route in ["audit", "backups", "users", "groups", "security", "updates", "sources"]:
            driver.find_element("css selector", f'#navigation a[href="/{route}"]').click()
            WebDriverWait(driver, 5).until(lambda d: d.find_element("css selector", f'#navigation a[aria-current="page"][href="/{route}"]'))
            assert len(driver.find_elements("css selector", inventory + " button:disabled")) == 6, route
            assert len(driver.find_elements("css selector", inventory + " a")) == 1, route
        field('source-catalog')
        snapshot('software-sources')
        Select(field('source-kind')).select_by_visible_text('Integration')
        WebDriverWait(driver, 5).until(lambda d: 'VMware OVA' not in field('source-catalog').text)
        driver.find_element('css selector','tr[data-artifact] button').click()
        rejected = root/'invalid-artifact'
        rejected.write_bytes(b'wrong checksum')
        field('artifact-file').send_keys(str(rejected))
        click('Verify and cache')
        wait('SHA-256 mismatch')
        assert not list((root/'artifacts').glob('*.artifact'))
        click('Back to catalog')
        field('source-settings').click()
        field('enable-bucket').click()
        field('bucket-name').send_keys('example-cache')
        field('bucket-secret').send_keys('synthetic')
        driver.set_window_size(390,844)
        snapshot('mobile-software-settings')
        driver.set_window_size(1360,940)
        field('source-cancel').click()
        field('source-settings').click()
        assert not field('enable-bucket').is_selected()
        field('source-cancel').click()
        print('PASS source filter, unapproved file rejection and discarded S3 settings',flush=True)
        if '--sources' in sys.argv:
            sys.exit(0)
        driver.find_element("css selector", inventory + ' a[href="/?view=Connection"]').click()
        wait('Connect to vCenter')
        print('PASS clean install infrastructure controls remain disabled across administration pages')
        # Start the deployment flow at the default URL so refresh resumes the active job.
        driver.get(base)
        wait("Connect to vCenter")
        guide = driver.find_element('css selector', '.account-guide summary')
        guide.click()
        wait('VirtualMachine.Inventory.Delete')
        snapshot('account-guide')
        guide.click()
        assert not (root/'setup-token').exists()
        assert field('url').get_attribute('value') == ''
        assert field('url').get_attribute('placeholder') == 'https://vcenter.example.com/'
        snapshot('settings')
        driver.set_window_size(390,844)
        snapshot('mobile-settings')
        driver.set_window_size(1360,940)
        field('url').send_keys('https://vcenter.example.invalid/')
        field('username').send_keys('invalid')
        field('vc-password').send_keys('synthetic')
        click('Test connection')
        wait('rejected')
        field('username').send_keys('2')
        click('Test connection')
        wait('Save and continue')
        click('Save and continue')
        wait('Cluster settings')
        if '--placement' in sys.argv:
            wait('Choose a vSphere cluster')
            compute = Select(field('compute-resource'))
            assert 'Standalone ESXi host' in compute.options[1].text
            assert '3 hosts' in compute.options[2].text
            compute.select_by_index(1)
            wait('All VMs will share')
            driver.find_element('css selector', '.ask-toggle').click()
            wait('Why is host separation unavailable?')
            field('ask-input').send_keys('Why is DRS disabled?', Keys.ENTER)
            wait('A standalone host runs every VM on one server.')
            click('VIP pool')
            wait('On this page · How do I reserve a Kubernetes VIP?')
            assert 'Why is DRS disabled?' in field('ask-panel').text
            field('ask-input').send_keys('how do I create my first cluster?', Keys.ENTER)
            wait('Open New cluster')
            field('ask-input').send_keys('next question')
            driver.execute_script('window.guideTest = document.querySelector("#ask-panel")')
            driver.find_elements('css selector', '.ask-open[href="/?view=Create"]')[-1].click()
            wait('Choose a vSphere cluster')
            assert driver.execute_script('return window.guideTest === document.querySelector("#ask-panel")')
            assert field('ask-input').get_attribute('value') == 'next question'
            assert 'how do I create my first cluster?' in field('ask-panel').text
            snapshot('placement-assistant-link')
            field('ask-input').send_keys(Keys.ESCAPE)
            WebDriverWait(driver, 5).until(lambda d: not d.find_elements('id', 'ask-panel'))
            Select(field('compute-resource')).select_by_index(1)
            wait('All VMs will share')
            assert not driver.find_elements('id', 'new-pool')
            assert field('datastore').get_attribute('value') == 'store'
            assert not Select(field('datastore')).options[1].is_enabled()
            driver.find_element('xpath', '//summary[normalize-space(.)="Advanced settings"]').click()
            assert not driver.find_element('xpath', '//label[contains(., "Separate control planes")]/input').is_enabled()
            driver.find_element('xpath', '//summary[normalize-space(.)="Advanced settings"]').click()
            Select(field('compute-resource')).select_by_index(2)
            wait('New child resource pool')
            driver.execute_script("arguments[0].scrollIntoView({block:'center',behavior:'instant'})",field('compute-resource'))
            snapshot('placement')
            if '--guide-links' in sys.argv:
                driver.set_window_size(1650,980)
                driver.find_element('xpath', '//summary[normalize-space(.)="Advanced settings"]').click()
                driver.find_element('css selector','.ask-toggle').click()
                field('ask-input')
                pick(driver.find_element('css selector','.capacity-role[data-ask-topic="workers"] p span:nth-child(2)'), False)
                wait('Asking about Worker RAM')
                field('ask-input').send_keys(Keys.CONTROL,'a',Keys.NULL,'what happens if I increase this to 12 GiB?',Keys.ENTER)
                wait('36 GiB RAM')
                assert 'How do I add or remove workers?' not in field('ask-panel').text
                field('ask-input').send_keys('next question')
                pick(field('worker-ram').find_element('xpath','..'), False)
                wait('Asking about Worker RAM')
                assert field('ask-input').get_attribute('value') == 'next question'
                field('worker-ram').send_keys(Keys.CONTROL,'a',Keys.NULL,'10')
                field('ask-input').send_keys(Keys.CONTROL,'a',Keys.NULL,'What if I change this to 12 GiB?',Keys.ENTER)
                wait('Current setting is 10.')
                wait('36 GiB RAM')
                snapshot('picker-ram')
                pick(field('name'))
                wait('Current setting is ' + field('name').get_attribute('value'))
                pick(field('schedule'))
                wait('Current setting is off.')
                assert not field('schedule').is_selected()
                print('PASS in-place create link with chat and draft preserved', flush=True)
                sys.exit(0)
        snapshot('config')
        guide = driver.find_element('css selector', '.placement-guide summary')
        driver.execute_script("arguments[0].scrollIntoView({block:'center'})",guide)
        guide.click()
        wait('Talos-Dev')
        snapshot('placement-guide')
        driver.set_window_size(390,844)
        snapshot('mobile-placement-guide')
        driver.set_window_size(1360,940)
        guide.click()
        wait('VMs/' + field('name').get_attribute('value'))
        help_button = driver.find_element('css selector', '[aria-label="About Reserved Kubernetes VIP"]')
        help_button.click()
        wait('Each node also needs')
        driver.save_screenshot(str(root/'help-dark.png'))
        help_button.send_keys(Keys.ESCAPE)
        WebDriverWait(driver, 5).until(lambda d: 'Each node also needs' not in text())
        driver.find_element('xpath', '//summary[normalize-space(.)="Advanced settings"]').click()
        Select(field('topology')).select_by_value('Compact')
        wait('3 virtual machines')
        drs = driver.find_element('xpath', '//label[contains(., "Separate control planes across ESXi hosts")]/input')
        panel = driver.find_element('css selector', '.capacity-summary')
        driver.execute_script("arguments[0].scrollIntoView({block:'center'})", drs)
        def panel_top():
            return driver.execute_script("return arguments[0].getBoundingClientRect().top", panel)
        before = panel_top()
        assert 0 < before < 120
        drs.click()
        wait('DRS separation · control planes')
        assert abs(panel_top() - before) < 1, (before, panel_top())
        snapshot('drs-capacity')
        drs.click()
        WebDriverWait(driver, 5).until(lambda d: 'DRS separation · control planes' not in text())
        assert abs(panel_top() - before) < 1
        Select(field('topology')).select_by_value('Standard')
        print('PASS capacity stays visible when DRS warnings appear and clear', flush=True)
        field('worker-cpu').send_keys(Keys.CONTROL,'a')
        field('worker-cpu').send_keys('6')
        WebDriverWait(driver, 5).until(lambda d: d.find_element('css selector','.totals dd').text == '18')
        field('worker-cpu').send_keys(Keys.CONTROL,'a')
        field('worker-cpu').send_keys('4')
        Select(field('topology')).select_by_value('Sandbox')
        wait('No control-plane redundancy')
        assert field('schedule').is_selected()
        assert driver.find_element('css selector','.totals dd').text == '2'
        Select(field('topology')).select_by_value('Standard')
        driver.find_element('xpath', '//summary[contains(., "Named worker groups")]').click()
        Select(field('group-type')).select_by_value('runner')
        click('Add worker group')
        wait('ARC scales')
        snapshot('worker-group')
        click('Remove group')
        driver.find_element('xpath', '//summary[normalize-space(.)="Save environment profile"]').click()
        field('profile-name').send_keys('Development')
        click('Save new profile')
        wait('Saved placement and sizing for Development')
        Select(field('profile')).select_by_value('')
        Select(field('profile')).select_by_value('Development')
        field('new-pool').send_keys('Team')
        talos = 'v1.14.6' if '--ova' in sys.argv else 'v1.14.7'
        Select(field('talos-version')).select_by_value(talos)
        Select(field('kubernetes-version')).select_by_value('1.37.0')
        field('labels').send_keys('env=dev')
        driver.execute_script("arguments[0].scrollIntoView({block:'center'})", field('gateway'))
        snapshot('advanced')
        assert not field('vip').is_enabled()
        click('Manage VIP pool')
        wait('Network-approved VIPs')
        field('vip-list').send_keys('192.0.2.99, invalid')
        click('Add VIPs')
        wait('No addresses were added')
        field('vip-list').send_keys(Keys.CONTROL,'a')
        field('vip-list').send_keys('192.0.2.99, 192.0.2.100, 192.0.2.99')
        click('Add VIPs')
        wait('2 available')
        click('Close VIP pool')
        wait('Manage VIP pool')
        Select(field('vip')).select_by_value('192.0.2.99')
        Select(field('gateway')).select_by_value('192.0.2.100')
        assert len(Select(field('f5')).options) == 1
        Select(field('gateway')).select_by_value('')
        cluster = field('name').get_attribute('value')
        field('cluster-folder').send_keys('Shared')
        wait('VMs/Shared')
        click('Run preflight')
        wait('is not empty')
        assert 'VMs/Shared' in text()
        assert not driver.find_element('xpath', '//button[normalize-space(.)="Deploy"]').is_enabled()
        wait('env=dev')
        wait(f'Talos {talos} · Kubernetes 1.37.0')
        field('accept-pool').click()
        field('accept-folder').click()
        wait('Preflight passed')
        snapshot('review')
        click('Deploy')
        wait('Deployment details')
        wait('Running')
        assert 'Retry deployment' not in text() and 'Cancel deployment' in text()
        layout = 'Standard · 3 control planes · 2 workers'
        assert layout in text() and '/ 5 VMs recorded' in text()
        animation = "return getComputedStyle(document.querySelector('.deployment-progress'),'::before').animationName"
        assert driver.execute_script(animation) == 'deployment-spin'
        driver.execute_cdp_cmd('Emulation.setEmulatedMedia', {'features':[{'name':'prefers-reduced-motion','value':'reduce'}]})
        assert driver.execute_script(animation) == 'none'
        driver.execute_cdp_cmd('Emulation.setEmulatedMedia', {'features':[]})
        snapshot('progress')
        click('View activity')
        assert driver.find_element('css selector', '.deployment-progress').is_displayed()
        driver.set_window_size(390,844)
        snapshot('mobile-progress')
        driver.set_window_size(1360,940)
        driver.refresh()
        if '--ova' in sys.argv:
            wait('Supply a VMware image manually')
            wait('siderolabs/vmtoolsd-guest-agent')
            image = Path(sys.argv[sys.argv.index('--ova') + 1]).resolve()
            panel = driver.find_element('css selector', '.ova-recovery')
            assert panel.find_element('css selector', 'a').get_attribute('href').endswith('/v1.14.6/vmware-amd64.ova')
            panel.find_element('css selector', 'summary').click()
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})", panel)
            snapshot('ova')
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})", panel)
            driver.save_screenshot(str(root/'ova-panel.png'))
            driver.set_window_size(390,844)
            snapshot('mobile-ova')
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})", panel)
            driver.save_screenshot(str(root/'ova-panel-mobile.png'))
            driver.set_window_size(1360,940)
            assert driver.execute_async_script("""
                const done = arguments[0], url = document.querySelector('[data-ova-size]').action;
                fetch(url, {method:'POST', body:new Blob(['x'],{type:'application/octet-stream'})})
                    .then(r=>done(r.status));
            """) == 403
            upload = panel.find_element('css selector', 'input[type=file]')
            bad = root/'wrong.ova'
            bad.write_bytes(b'invalid')
            upload.send_keys(str(bad))
            click('Verify and cache')
            wait('File size mismatch')
            with bad.open('wb') as f:
                f.truncate(image.stat().st_size)
            upload.send_keys(str(bad))
            click('Verify and cache')
            wait('failed integrity verification')
            assert not list((root/'images').glob('*'))
            upload.send_keys(str(image))
            click('Verify and cache')
            wait('SHA-256 verified')
            assert 'Paused' in text() and 'Retry deployment' in text()
            assert (root/'images'/'7259ba55ecaa2452c52e718f943545804c0ade583c068db9ee6d34e08ea65de7.ova').exists()
            click('Retry deployment')
            wait('Cluster ready')
            sys.exit(0)
        if '--import-denial' in sys.argv:
            wait('vCenter denied OVA import')
            click('Review failed import')
            wait('Confirm failed import')
            name = field('import-vm-name').text
            assert not driver.find_elements('css selector', '.deployment-progress')
            driver.execute_cdp_cmd('Browser.grantPermissions', {'origin': base, 'permissions': ['clipboardReadWrite', 'clipboardSanitizedWrite']})
            driver.find_element('css selector', 'button[aria-label="Copy VM name"]').click()
            wait('Copied')
            assert driver.execute_async_script('let done=arguments[0];navigator.clipboard.readText().then(done)') == name
            field('failed-import').send_keys(Keys.CONTROL, 'v')
            assert field('failed-import').get_attribute('value') == name
            assert not driver.find_element('xpath', '//button[normalize-space(.)="Retry failed import"]').is_enabled()
            driver.find_element('css selector', '.ops-overview .well input[type=checkbox]').click()
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})",field('failed-import'))
            snapshot('failed-import')
            click('Retry failed import')
        else:
            wait('Import timed out')
            assert 'Paused' in text() and 'Retry deployment' in text()
            snapshot('error')
            click('Retry deployment')
        wait('Kubernetes readiness')
        assert 'Retry deployment' not in text()
        wait('4 / 5 nodes ready')
        wait('Kubernetes node usage')
        assert len(driver.find_elements('css selector', '.readiness')) == 1
        snapshot('success')
        if '--network-picker' in sys.argv:
            driver.set_window_size(1800,1020)
            click('Check migration risks')
            wait('Review network agents')
            driver.find_element('css selector','.ask-toggle').click()
            wait('What would you like to do?')
            block = driver.find_element('css selector','[data-ask-label="Review network agents"]')
            for selector in ('strong','code','button'):
                pick(block.find_element('css selector',selector))
                expected = 'Copy transfers' if selector == 'button' else 'Lists DaemonSets across all namespaces'
                WebDriverWait(driver,5).until(lambda d: expected in d.find_elements('css selector','.ask-turn')[-1].text)
            assert not block.find_element('css selector','[role=status]').text
            snapshot('picker-command')
            click('Health')
            wait('2 of 3 uncordoned without hard taints')
            snapshot('picker-scheduling')
            click('Clusters')
            wait('Standard · 3 control planes')
            cluster = WebDriverWait(driver,5).until(lambda d: d.find_element('css selector','td[data-label="Cluster"]'))
            for selector in ('small','button'):
                pick(cluster.find_element('css selector',selector))
                WebDriverWait(driver,5).until(lambda d: 'Standard · 3 control planes' in d.find_elements('css selector','.ask-turn')[-1].text)
                answer = driver.find_elements('css selector','.ask-turn')[-1].text
                assert 'Open New cluster' not in answer and cluster.find_element('css selector','button').text in answer
            snapshot('picker-layout')
            click('Machines')
            wait('02:00:00:00:00:02')
            cells = driver.find_elements('css selector','td[data-label="Network"]')
            pick(cells[1].find_element('css selector', 'small'), False)
            field('ask-input').send_keys('what is my mac and ip here?', Keys.ENTER)
            WebDriverWait(driver,5).until(lambda d: '02:00:00:00:00:02' in field('ask-panel').text)
            answer = field('ask-panel').text
            assert '192.0.2.2' in answer and '192.0.2.1' not in answer and 'Do node IP addresses' not in answer
            pick(cells[0])
            WebDriverWait(driver,5).until(lambda d: '02:00:00:00:00:01' in field('ask-panel').text)
            assert '192.0.2.1' in field('ask-panel').text
            snapshot('picker-network')
            link = driver.find_elements('css selector','.machine-link')[-1]
            name = link.text
            pick(link)
            wait('Displayed value is ' + name)
            assert not driver.find_elements('css selector','.machine-detail')
            field('ask-input').send_keys(Keys.ESCAPE)
            WebDriverWait(driver,5).until(lambda d: not d.find_elements('id','ask-panel'))
            field('fleet-search').send_keys('worker')
            WebDriverWait(driver,5).until(lambda d: len(d.find_elements('css selector','.machine-link')) == 2)
            for width in (1600,390):
                driver.set_window_size(width,900)
                target = driver.find_elements('css selector','.machine-link')[-1]
                name = target.text
                target.click()
                wait('Back to machines')
                assert name in driver.find_element('css selector','.machine-detail').text
                assert not driver.find_element('css selector','.fleet-view').is_displayed()
                WebDriverWait(driver,5).until(lambda d: d.execute_script('''
                    const b = document.querySelector(".machine-detail button");
                    const rect = b.getBoundingClientRect();
                    return document.activeElement === b && rect.top >= document.querySelector(".masthead").getBoundingClientRect().bottom && rect.bottom < innerHeight;
                '''))
                wait('Configured capacity')
                snapshot('machine-detail-' + str(width))
                click('Back to machines')
                WebDriverWait(driver,5).until(lambda d: d.switch_to.active_element == target)
                assert field('fleet-search').get_attribute('value') == 'worker'
            print('PASS machine drill-down, immediate visibility, filter and focus return',flush=True)
            print('PASS network answers stay with the selected machine',flush=True)
            sys.exit(0)
        if '--rollout' in sys.argv:
            # Let the post-deployment inventory reconciliation record NIC identities before review.
            wait('MAC unknown →')
            click('Talos OS')
            wait("Review Kubernetes 1.37.1 in Maintenance")
            click('Review Kubernetes 1.37.1 in Maintenance')
            wait("Check maintenance readiness")
            click('Check maintenance readiness')
            wait('API server 1.37.0')
            field('maintenance-confirm').send_keys(cluster)
            driver.find_element('xpath','//label[contains(.,"I have current backups")]/input').click()
            WebDriverWait(driver, 5).until(lambda d: d.find_element("css selector","section[aria-labelledby=maintenance-title] button.primary").is_enabled())
            click('Upgrade Kubernetes to 1.37.1')
            wait('Waiting for pod readiness')
            panel = driver.find_element('css selector','.rollout')
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})",panel)
            assert 'Inventory changed' not in text()
            snapshot('kubernetes-progress')
            toggle = WebDriverWait(driver, 5).until(lambda d: d.find_element('css selector','.activity-toggle'))
            toggle.click()
            WebDriverWait(driver, 6).until(lambda d: 'API server' in field('active-work').text)
            assert '1.37.0 → 1.37.1' in field('active-work').text
            driver.save_screenshot(str(root/'kubernetes-activity.png'))
            toggle.click()
            driver.set_window_size(390,844)
            assert Select(driver.find_element('css selector','.ops-nav select')).first_selected_option.text == 'Maintenance'
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})", panel)
            snapshot('kubernetes-mobile')
            driver.set_window_size(1360,940)
            wait('Kubernetes 1.37.1 verified across 5 nodes')
            assert not driver.find_elements('css selector','.rollout')
            sys.exit(0)
        if '--screens' in sys.argv:
            def stable_screens(count):
                frames = driver.execute_async_script("""
                    const done = arguments[0], frames = [];
                    function measure() {
                        frames.push([...document.querySelectorAll('.screen-frame .xterm')]
                            .filter(el => el.offsetWidth)
                            .map(el => [el.getBoundingClientRect().width, el.getBoundingClientRect().height]));
                        if (frames.length === 24) done(frames.slice(6));
                        else requestAnimationFrame(measure);
                    }
                    requestAnimationFrame(measure);
                """)
                assert len(frames[0]) == count and all(w > 0 and h > 0 for w,h in frames[0])
                assert all(frame == frames[0] for frame in frames), 'Dashboard dimensions oscillated'
            click('Talos dashboard')
            wait('Start dashboards')
            assert not list((root/'scratch').glob('talos-job-dashboard-*'))
            click('Start dashboards')
            wait('Stream connected')
            WebDriverWait(driver, 10).until(lambda d: text().count('Last screen update') == 5)
            panel = driver.find_element("css selector", "talos-screens")
            assert driver.execute_async_script("""
                const done=arguments[0], form=document.querySelector('talos-screens form');
                const data=new URLSearchParams(new FormData(form));
                data.set('address','192.0.2.200');
                fetch(form.action,{method:'POST',body:data}).then(r=>done(r.status));
            """) == 409
            assert driver.execute_async_script("""
                const done=arguments[0], form=document.querySelector('talos-screens form');
                fetch(form.action,{method:'POST', body:new URLSearchParams({offset:0})}).then(r=>done(r.status));
            """) == 403
            driver.execute_script("arguments[0].scrollIntoView({block:'start'})", panel)
            stable_screens(5)
            snapshot('screens')
            click('Expand')
            wait('Show all')
            stable_screens(1)
            assert sum(x.is_displayed() for x in driver.find_elements('css selector', '.screen-grid article')) == 1
            driver.execute_script("arguments[0].scrollIntoView({block:'start'})", panel)
            driver.save_screenshot(str(root/'expanded.png'))
            click('Show all')
            stable_screens(5)
            first, second = panel.find_elements('css selector','article')[:2]
            viewer = driver.execute_script("return arguments[0].viewer", panel)
            def switch(action, expected):
                first.find_element('css selector', f'[data-action="{action}"]').click()
                WebDriverWait(driver, 6).until(lambda d: expected in first.find_element('css selector','.screen-frame').get_attribute('textContent'))
                assert second.find_element('css selector','[data-action="summary"]').get_attribute('aria-pressed') == 'true'
                assert driver.execute_script("return arguments[0].viewer", panel) == viewer
            switch('monitor','USER/SYSTEM')
            switch('resources','Resource Types')
            assert first.find_element('css selector','[data-action=end]').text == 'End'
            switch('summary','UUID')
            assert first.find_element('css selector','[data-action=end]').text == 'Follow tail'
            for action in ['pageUp','pageDown','home','end']:
                control = first.find_element('css selector', f'[data-action="{action}"]')
                control.click()
                WebDriverWait(driver, 3).until(lambda d: control.is_enabled())
                assert 'Control unavailable' not in text()
            assert driver.execute_async_script("""
                const done=arguments[0], panel=document.querySelector("talos-screens"), form=panel.querySelector("form");
                const body=new URLSearchParams(new FormData(form));
                body.set("action","enter");body.set("index","0");body.set("viewer",panel.viewer);
                fetch(form.action+"/navigate",{method:"POST",body}).then(r=>done(r.status));
            """) == 409
            Select(panel.find_element('css selector','[data-all]')).select_by_value('monitor')
            print("PASS per-node Summary, Monitor, Resources, rejected Enter and unchanged session",flush=True)
            WebDriverWait(driver, 10).until(lambda d: text().count('Last screen update') == 5)
            panel = driver.find_element('css selector','talos-screens')
            driver.execute_script("arguments[0].scrollIntoView({block:'start'})", panel)
            for index, frame in enumerate(panel.find_elements('css selector', '.screen-frame')):
                driver.execute_script("arguments[0].scrollIntoView({block:'center'})", frame)
                WebDriverWait(driver, 6).until(lambda d: 'USER/SYSTEM' in frame.get_attribute('textContent'))
                print("PASS native Monitor screen", index, flush=True)
            driver.execute_script("arguments[0].scrollIntoView({block:'start'})", panel)
            driver.save_screenshot(str(root/'monitor-view.png'))
            driver.set_window_size(390,844)
            snapshot('mobile-screens')
            stable_screens(5)
            driver.execute_script("arguments[0].scrollIntoView({block:'center'})", panel.find_element('css selector','article'))
            driver.save_screenshot(str(root/'nd-small.png'))
            click('Stop dashboards')
            wait('Start dashboards')
            assert not driver.find_elements('css selector', '.screen-grid .xterm')
            selector = Select(field('dashboard-nodes'))
            target = selector.options[-1].get_attribute('value')
            selector.select_by_value(target)
            WebDriverWait(driver, 5).until(lambda d: len(d.find_elements('css selector','.screen-grid article')) == 1)
            click('Start dashboards')
            wait('Stream connected')
            wait('Last screen update')
            assert driver.find_element('css selector','.screen-grid h3').text == target
            assert len(driver.find_elements('css selector','.screen-frame .xterm')) == 1
            assert not driver.find_element("css selector", ".screen-grid [data-name]").is_displayed()
            assert driver.execute_async_script('''
                const done=arguments[0], panel=document.querySelector("talos-screens"), form=panel.querySelector("form");
                const body=new URLSearchParams(new FormData(form));
                body.set("action","up");body.set("index","1");body.set("viewer",panel.viewer);
                fetch(form.action+"/navigate",{method:"POST",body}).then(r=>done(r.status));
            ''') == 400
            frame = driver.find_element('css selector','.screen-frame')
            driver.execute_script("arguments[0].scrollIntoView({block:'center'});arguments[0].focus()", frame)
            for key in [Keys.PAGE_UP, Keys.END]:
                driver.switch_to.active_element.send_keys(key)
                WebDriverWait(driver, 3).until(lambda d: not d.execute_script("return document.querySelector('talos-screens').panes[0].busy"))
                assert 'Control unavailable' not in text()
            snapshot('single-node')
            driver.set_window_size(1360,940)
            click('Overview')
            WebDriverWait(driver,8).until(lambda d: not list((root/'scratch').glob('talos-job-dashboard-*')))
            print("PASS dashboard multiplexing, expansion, restart and cleanup")
            sys.exit(0)
        click('VIP pool')
        wait('1 available · 1 in use')
        field('vip-list').send_keys('192.0.2.1')
        click('Add VIPs')
        wait('1 available · 2 in use')
        snapshot('vip-pool')
        click('New cluster')
        wait('Cluster settings')
        assert [o.get_attribute('value') for o in Select(field('vip')).options] == ['', '192.0.2.100']
        click('Machines')
        wait('Readiness totals')
        driver.execute_cdp_cmd('Browser.grantPermissions', {'origin': base, 'permissions': ['clipboardReadWrite', 'clipboardSanitizedWrite']})
        driver.find_element('css selector', '.copy').click()
        wait('Copied')
        assert driver.execute_async_script('let done=arguments[0];navigator.clipboard.readText().then(done)') == 'vm-1'
        field('fleet-search').send_keys('worker')
        WebDriverWait(driver, 5).until(lambda d: len(d.find_elements('css selector','tbody tr')) == 2)
        snapshot('machines')
        driver.set_window_size(390,844)
        snapshot('mobile-machines')
        driver.set_window_size(1360,940)
        click('Clusters')
        wait('Last probe')
        assert layout in text()
        snapshot('clusters')
        WebDriverWait(driver, 28).until(lambda d: '5 / 5' in text())
        print('PASS automatic readiness change',flush=True)
        click(cluster)
        wait('5 / 5 nodes ready')
        assert driver.execute_async_script("let done=arguments[0];fetch('/download/1/kubeconfig').then(r=>r.text()).then(done)")=='sensitive-value'
        click('Sign out')
        wait('Sign in')
        driver.get(base+'/download/1/talosconfig')
        wait('Sign in')
        snapshot('login')
        driver.set_window_size(390,844)
        snapshot('mobile-login')
        driver.set_window_size(1360,940)
        Select(field('appearance')).select_by_value('system')
        assert emulate('light') != emulate('dark')
        field('password').send_keys(password)
        click('Sign in')
        wait('Kubernetes readiness')
        assert 'Retry deployment' not in text()
        click('Talos OS')
        wait('Check Talos versions')
        wait('Next approved patch · v1.14.8')
        click('Review Kubernetes 1.37.1 in Maintenance')
        wait('approved Kubernetes patch from 1.37.0 to 1.37.1')
        click('Talos OS')
        click('Check Talos versions')
        wait('Update available · Talos v1.14.7 → v1.14.8')
        assert 'vmware-installer/' in driver.find_element('css selector','.ops-group').get_attribute('textContent')
        snapshot('update-path')
        wait('Start rolling upgrade')
        assert not driver.find_element('xpath', '//button[normalize-space(.)="Start rolling upgrade"]').is_enabled()
        field('upgrade-name').send_keys(cluster)
        field('upgrade-backup').click()
        driver.execute_script("arguments[0].scrollIntoView({block:'center'})",field('upgrade-backup'))
        snapshot('upgrade')
        driver.set_window_size(390,844)
        snapshot('mobile-upgrade')
        driver.set_window_size(1360,940)
        click('Start rolling upgrade')
        wait('Stop upgrade')
        assert 'Review teardown' not in text() and 'Retry deployment' not in text()
        driver.refresh()
        wait('Talos OS')
        click('Talos OS')
        wait('No newer verified patch')
        click('Activity')
        wait('Talos v1.14.8 verified on all five nodes')
        click('Talos OS')
        click('Check Talos versions')
        wait('Up to date')
        wait('Review rollback')
        click('Review rollback')
        wait('Start rolling rollback')
        field('rollback-name').send_keys(cluster)
        field('rollback-backup').click()
        field('rollback-risk').click()
        snapshot('rollback')
        click('Start rolling rollback')
        wait('Teardown')
        click('Activity')
        wait('Rolled back to Talos v1.14.7')
        click('Teardown')
        wait('Review teardown')
        click('Review teardown')
        wait('Type ' + cluster)
        reservations = driver.find_element('css selector', 'ul[aria-label="VIP reservations to release"]')
        assert reservations.text == 'Kubernetes API · 192.0.2.99'
        assert 'F5' not in text() and 'BIG-IP' not in text()
        driver.find_element('css selector', '.ops-teardown button[aria-label="Copy cluster name"]').click()
        wait('Copied')
        assert driver.execute_async_script('let done=arguments[0];navigator.clipboard.readText().then(done)') == cluster
        assert field('confirm-name').get_property('value') == ''
        assert not driver.find_element('xpath', '//button[normalize-space(.)="Destroy cluster"]').is_enabled()
        field('confirm-name').send_keys('wrong')
        assert not driver.find_element('xpath', '//button[normalize-space(.)="Destroy cluster"]').is_enabled()
        field('confirm-name').send_keys(Keys.CONTROL, 'a')
        field('confirm-name').send_keys(Keys.CONTROL, 'v')
        snapshot('teardown')
        click('Destroy cluster')
        wait('Recorded VMs removed')
        assert 'Retry deployment' not in text() and 'Review teardown' not in text()
        assert driver.execute_async_script("let done=arguments[0];fetch('/download/1/kubeconfig').then(r=>done(r.status))")==404
        click('VIP pool')
        wait('3 available · 0 in use')
        driver.find_element('css selector', '[aria-label="Remove 192.0.2.1 from pool"]').click()
        wait('Remove VIP')
        click('Cancel')
        wait('3 available · 0 in use')
        driver.find_element('css selector', '[aria-label="Remove 192.0.2.1 from pool"]').click()
        wait('Remove VIP')
        click('Remove VIP')
        wait('2 available · 0 in use')
        click('Recovery')
        wait('Find existing clusters')
        click('Search vCenter')
        wait('Review import')
        snapshot('discovery')
        click('Review import')
        wait('Verify and import')
        Select(field('recovery-vip')).select_by_value('192.0.2.99')
        backup = root / 'backup'
        backup.write_text('invalid')
        field('backup').send_keys(str(backup))
        click('Verify and import')
        wait('single-cluster')
        valid = root / 'valid'
        valid.write_text("context: recovered\ncontexts:\n    recovered:\n        endpoints:\n            - 192.0.2.1\n        ca: YWJj\n        crt: YWJj\n        key: YWJj\n")
        field('backup').send_keys(str(valid))
        click('Verify and import')
        wait('Imported for monitoring')
        assert 'Review teardown' not in text() and 'Check Talos versions' not in text()
        snapshot('recovered')
        click('Recovery')
        wait('Find existing clusters')
        click('Search vCenter')
        wait('Already in manager')
        assert 'Review import' not in text() and 'Repair downloads' not in text()
        click('Open deployment')
        wait('Imported for monitoring')
        import sqlite3
        with sqlite3.connect(root/'manager.db') as db:
            db.execute("UPDATE Jobs SET Kubeconfig='corrupt' WHERE Name='recovered'")
        assert driver.execute_async_script("let done=arguments[0];fetch('/download/2/kubeconfig').then(r=>done(r.status))")==409
        click('Recovery')
        wait('Find existing clusters')
        click('Search vCenter')
        wait('Repair downloads')
        assert 'Review import' not in text()
        click('Repair downloads')
        wait('Replace the pair')
        field('backup').send_keys(str(valid))
        driver.find_element('css selector','fieldset input[type=checkbox]').click()
        click('Verify and recover downloads')
        wait('Imported for monitoring')
        click('Activity')
        wait('Recovered downloads after verifying cluster membership')
        assert driver.execute_async_script("let done=arguments[0];fetch('/download/2/kubeconfig').then(r=>r.text()).then(done)")=='sensitive-value'
        click('vCenter settings')
        wait('Add vCenter')
        click('Add vCenter')
        wait('Cancel adding vCenter')
        wait('Connect to vCenter')
        field('url').send_keys('https://second.example.invalid/')
        field('username').send_keys('second')
        field('vc-password').send_keys('synthetic')
        click('Test connection')
        wait('Save and continue')
        click('Save and continue')
        wait('Cluster settings')
        wait('https://second.example.invalid/')
        click('Recovery')
        wait('Find existing clusters')
        click('Search vCenter')
        wait('Review import')
        assert 'Already in manager' not in text()
        click('Clusters')
        wait('vCenter for new clusters')
        selector = driver.find_element('xpath', '//label[contains(.,"vCenter for new clusters")]/select')
        Select(selector).select_by_value('https://vcenter.example.invalid/')
        click('Recovery')
        wait('Find existing clusters')
        click('Search vCenter')
        wait('Already in manager')
        print("PASS vCenter identity isolation with overlapping inventory IDs")
    except Exception:
        print(text()[:1200],driver.get_log('browser')[-3:])
        raise
