import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { AppComponent } from './app.component';

describe('AppComponent', () => {
  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [AppComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
  });

  function createComponent() {
    const fixture = TestBed.createComponent(AppComponent);
    TestBed.inject(HttpTestingController).expectOne('api/weatherforecast').flush([]);
    return fixture;
  }

  it('should create the app', () => {
    const fixture = createComponent();
    const app = fixture.componentInstance;
    expect(app).toBeTruthy();
  });

  it(`should have the 'weather' title`, () => {
    const fixture = createComponent();
    const app = fixture.componentInstance;
    expect(app.title).toEqual('weather');
  });

  it('should render title', () => {
    const fixture = createComponent();
    fixture.detectChanges();
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('h1')?.textContent).toContain('Hello, weather');
  });

  it('should render forecasts when the request completes', async () => {
    const fixture = TestBed.createComponent(AppComponent);
    fixture.autoDetectChanges();
    TestBed.inject(HttpTestingController).expectOne('api/weatherforecast').flush([
      { date: '2026-12-02', temperatureC: 10, temperatureF: 50, summary: 'Cool' }
    ]);

    await fixture.whenStable();

    const compiled = fixture.nativeElement as HTMLElement;
    const cells = Array.from(compiled.querySelectorAll('tbody td'), cell => cell.textContent?.trim());
    expect(cells).toEqual(['2026-12-02', '10', '50', 'Cool']);
  });
});
